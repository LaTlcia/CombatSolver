using System.Buffers;
using System.Diagnostics;

namespace CombatSolver;

internal interface IPressureDevice : IDisposable
{
    string Name { get; }
    void Score(PressureBatch batch, bool checkGuard = false);
}

internal interface IValueDevice
{
    void Infer(ReadOnlySpan<float> rows, Span<float> scores, bool checkGuard = false);
}

internal enum PressureDeviceState { Created, Initializing, Ready, Draining, Disposed, Failed }

internal sealed class PressureDeviceSession(Func<IPressureDevice> create) : IDisposable
{
    private const int Capacity = 4, MaxRows = 8192;
    private readonly object gate = new();
    private readonly Queue<Job> queue = new(Capacity);
    private readonly Job[] active = new Job[Capacity];
    private int activeCount;
    private readonly TaskCompletionSource<bool> initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? owner;
    private long generation, mergedDispatches;
    private volatile PressureDeviceState state;
    internal PressureDeviceState State => state;
    internal string? Adapter { get; private set; }
    internal string? Failure { get; private set; }
    internal long MergedDispatches => Interlocked.Read(ref mergedDispatches);
    internal int Pending { get { lock (gate) return queue.Count; } }

    // No caller memory crosses the queue. Only the owner releases active inputs,
    // even after a timeout has already sent all waiting lanes back to the CPU.
    private sealed class Job(long generation, int timeoutMs)
    {
        internal readonly long Generation = generation;
        internal readonly long Deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * timeoutMs / 1000;
        internal readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal PressureBatch? Pressure;
        internal float[]? Features;
        internal float[] Scores = [];
        internal int Count => Scores.Length / CombatValueNetwork.Outputs;
        internal PressureBenchmark? Auto;
        internal bool Benchmark;
        internal void Release()
        {
            if (Features != null) ArrayPool<float>.Shared.Return(Features);
            Features = null;
        }
    }

    internal void Start()
    {
        lock (gate)
        {
            if (state != PressureDeviceState.Created) return;
            state = PressureDeviceState.Initializing;
            owner = new Thread(Run) { Name = "CombatSolver GPU compute", IsBackground = true };
            owner.Start();
        }
    }

    internal bool WaitReady(int timeoutMs)
    {
        if (!initialized.Task.Wait(timeoutMs)) Fail("GPU initialization timed out");
        return state == PressureDeviceState.Ready;
    }

    internal bool Dispatch(PressureBatch batch, int timeoutMs)
    {
        if (state != PressureDeviceState.Ready) return false;
        var job = new Job(Volatile.Read(ref generation), timeoutMs) { Pressure = batch.Detach() };
        return Dispatch(job, batch.Scores.AsSpan(0, batch.Count));
    }

    // Auto passes the measured cutovers, forced mode passes null. Benchmarks are
    // kept separate so their end-to-end latency describes the stated row count.
    internal bool DispatchValues(ReadOnlySpan<float> rows, Span<float> output, int timeoutMs,
        PressureBenchmark? auto = null, bool benchmark = false)
    {
        int count = rows.Length / CombatValueNetwork.Inputs;
        if (rows.Length % CombatValueNetwork.Inputs != 0 || output.Length != count * CombatValueNetwork.Outputs)
            throw new ArgumentException("Invalid value dispatch dimensions.");
        if (state != PressureDeviceState.Ready || count is < CombatValueNetwork.MinQueuedRows or > MaxRows)
            return false;
        var job = new Job(Volatile.Read(ref generation), timeoutMs)
        {
            Scores = new float[output.Length], Features = ArrayPool<float>.Shared.Rent(rows.Length),
            Auto = auto, Benchmark = benchmark
        };
        rows.CopyTo(job.Features);
        return Dispatch(job, output);
    }

    private bool Dispatch(Job job, Span<float> output)
    {
        lock (gate)
        {
            if (state != PressureDeviceState.Ready || generation != job.Generation || queue.Count == Capacity)
            {
                job.Release();
                return false;
            }
            queue.Enqueue(job);
            Monitor.Pulse(gate);
        }
        long ticks = job.Deadline - Stopwatch.GetTimestamp();
        if (ticks <= 0 || !job.Done.Task.Wait((int)Math.Ceiling(ticks * 1000d / Stopwatch.Frequency)))
        {
            Fail("GPU dispatch timed out");
            return false;
        }
        lock (gate)
        {
            if (!job.Done.Task.Result || state != PressureDeviceState.Ready || generation != job.Generation) return false;
            if (Stopwatch.GetTimestamp() >= job.Deadline)
            {
                Fail("GPU dispatch timed out");
                return false;
            }
            if (job.Pressure != null) job.Pressure.Scores.AsSpan(0, output.Length).CopyTo(output);
            else job.Scores.CopyTo(output);
            return true;
        }
    }

    private void Run()
    {
        try
        {
            if (state != PressureDeviceState.Initializing) return;
            using var device = create();
            Adapter = device.Name;
            foreach (bool tail in new[] { true, false })
            {
                if (state != PressureDeviceState.Initializing) return;
                using var sample = HardwareAcceleration.Fixture(tail ? 65 : 128, tail);
                device.Score(sample, checkGuard: tail);
                HardwareAcceleration.Verify(sample);
            }
            if (device is IValueDevice network)
                foreach (int n in new[] { 65, 512, 2048 })
                {
                    if (state != PressureDeviceState.Initializing) return;
                    var rows = HardwareAcceleration.ValueFixture(n);
                    var scores = new float[n * CombatValueNetwork.Outputs];
                    network.Infer(rows, scores, checkGuard: n == 65);
                    HardwareAcceleration.VerifyValues(rows, scores, gpu: true);
                }
            lock (gate)
            {
                if (state != PressureDeviceState.Initializing) return;
                state = PressureDeviceState.Ready;
                initialized.TrySetResult(true);
            }
            while (NextBatch(out int count))
            {
                var first = active[0];
                bool dispatched = false;
                if (first.Pressure is { } pressure)
                {
                    device.Score(pressure);
                    dispatched = true;
                }
                else if (device is IValueDevice values && (first.Auto == null || first.Auto.UseValueGpu(count)))
                {
                    Infer(values, count);
                    dispatched = true;
                }
                lock (gate)
                {
                    if (state == PressureDeviceState.Ready && Expired()) Fail("GPU dispatch timed out");
                    for (int i = 0; i < activeCount; ++i)
                    {
                        var job = active[i];
                        job.Done.TrySetResult(dispatched && state == PressureDeviceState.Ready && job.Generation == generation);
                    }
                    ReleaseActive();
                }
            }
        }
        catch (Exception error)
        {
            // A driver failure terminates this session and wakes every lane.
            Fail($"{error.GetType().Name}: {error.Message}");
        }
        finally
        {
            lock (gate)
            {
                ReleaseActive();
                if (state == PressureDeviceState.Draining) state = PressureDeviceState.Disposed;
            }
        }
    }

    // Drain already queued lanes opportunistically. Never sleep to fill a batch.
    private bool NextBatch(out int count)
    {
        lock (gate)
        {
            count = 0;
            while (state == PressureDeviceState.Ready && queue.Count == 0) Monitor.Wait(gate);
            if (state != PressureDeviceState.Ready) return false;
            var first = active[activeCount++] = queue.Dequeue();
            count = first.Count;
            if (first.Pressure == null && !first.Benchmark)
                while (queue.TryPeek(out var next) && next.Pressure == null && !next.Benchmark &&
                    ReferenceEquals(next.Auto, first.Auto) && count + next.Count <= MaxRows)
                {
                    count += next.Count;
                    active[activeCount++] = queue.Dequeue();
                }
            if (!Expired()) return true;
            Fail("GPU dispatch timed out");
            return false;
        }
    }

    private bool Expired()
    {
        long now = Stopwatch.GetTimestamp();
        for (int i = 0; i < activeCount; i++)
            if (active[i].Generation != generation || now >= active[i].Deadline) return true;
        return false;
    }

    private void Infer(IValueDevice device, int count)
    {
        const int width = CombatValueNetwork.Inputs;
        if (activeCount == 1)
        {
            device.Infer(active[0].Features.AsSpan(0, count * width), active[0].Scores);
            CheckFinite(active[0].Scores);
            return;
        }
        var rows = ArrayPool<float>.Shared.Rent(count * width);
        var output = ArrayPool<float>.Shared.Rent(count * CombatValueNetwork.Outputs);
        try
        {
            int offset = 0;
            for (int i = 0; i < activeCount; ++i)
            {
                var job = active[i];
                job.Features.AsSpan(0, job.Count * width).CopyTo(rows.AsSpan(offset));
                offset += job.Count * width;
            }
            var scores = output.AsSpan(0, count * CombatValueNetwork.Outputs);
            device.Infer(rows.AsSpan(0, offset), scores);
            CheckFinite(scores);
            Interlocked.Increment(ref mergedDispatches);
            for (int i = 0; i < activeCount; i++)
            {
                var result = active[i].Scores;
                scores[..result.Length].CopyTo(result);
                scores = scores[result.Length..];
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(rows);
            ArrayPool<float>.Shared.Return(output);
        }
    }

    private static void CheckFinite(ReadOnlySpan<float> scores)
    {
        foreach (float score in scores)
            if (!float.IsFinite(score)) throw new InvalidDataException("Non-finite GPU value score");
    }

    private void ReleaseActive()
    {
        for (int i = 0; i < activeCount; i++) active[i].Release();
        Array.Clear(active, 0, activeCount);
        activeCount = 0;
    }

    internal void Fail(string error) => Drain(error);

    private void Drain(string? error)
    {
        lock (gate)
        {
            if (state is PressureDeviceState.Disposed or PressureDeviceState.Failed) return;
            if (state == PressureDeviceState.Draining && error == null) return;
            Failure = error;
            state = error == null ? PressureDeviceState.Draining : PressureDeviceState.Failed;
            Interlocked.Increment(ref generation);
            initialized.TrySetResult(false);
            for (int i = 0; i < activeCount; i++) active[i].Done.TrySetResult(false);
            while (queue.TryDequeue(out var job))
            {
                job.Release();
                job.Done.TrySetResult(false);
            }
            Monitor.PulseAll(gate);
            if (owner == null && error == null) state = PressureDeviceState.Disposed;
        }
    }

    public void Dispose()
    {
        Drain(null);
        if (owner != null && owner != Thread.CurrentThread && !owner.Join(500))
            Fail("GPU owner did not stop before shutdown deadline");
    }
}
