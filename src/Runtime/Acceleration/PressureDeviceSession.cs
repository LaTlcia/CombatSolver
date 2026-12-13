using System.Buffers;
using System.Diagnostics;

namespace CombatSolver;

internal interface IPressureDevice : IDisposable
{
    string Name { get; }
    void Score(PressureBatch batch, bool checkGuard = false);
}

internal enum NetworkKind { Value, Policy, Choice }

internal static class NetworkLayout
{
    internal static int Inputs(this NetworkKind kind) => kind switch
    {
        NetworkKind.Value => CombatValueNetwork.Inputs,
        NetworkKind.Policy => CombatPolicyNetwork.Inputs,
        NetworkKind.Choice => CombatChoiceNetwork.Inputs,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static int Outputs(this NetworkKind kind) => kind switch
    {
        NetworkKind.Value => CombatValueNetwork.Outputs,
        NetworkKind.Policy => CombatPolicyNetwork.Outputs,
        NetworkKind.Choice => CombatChoiceNetwork.Outputs,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static int MinQueuedRows(this NetworkKind kind) => kind switch
    {
        NetworkKind.Value => CombatValueNetwork.MinQueuedRows,
        NetworkKind.Policy => CombatPolicyNetwork.MinQueuedRows,
        NetworkKind.Choice => CombatChoiceNetwork.MinQueuedRows,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static int AutoThreshold(this NetworkKind kind) => kind == NetworkKind.Value ? 512 : 1024;
}

// Cumulative action counts for up to four parents. Unused cuts repeat
// the final count. Default means independent full rows, also used for the
// raw 96-float policy self-test. The three cuts fit the existing push block.
internal readonly record struct PolicySegments(int End1, int End2, int End3)
{
    internal const int MaxParents = 4;
    internal bool Packed => End1 != 0;
    internal static PolicySegments Single(int count) => new(count, count, count);

    internal static int Length(int count, int parents) =>
        checked(parents * CombatPolicyNetwork.StateWidth + count * CombatPolicyNetwork.ActionWidth);

    internal int InputLength(int count)
    {
        if (End1 <= 0 || End1 > End2 || End2 > End3 || End3 > count ||
            End1 == End2 && End1 < count || End2 == End3 && End2 < count)
            throw new ArgumentException("Invalid policy batch boundaries.");
        return Length(count, End1 == count ? 1 : End2 == count ? 2 : End3 == count ? 3 : 4);
    }

    internal int GroupCount(int count) =>
        (End1 + 3) / 4 + (End2 - End1 + 3) / 4 + (End3 - End2 + 3) / 4 + (count - End3 + 3) / 4;

    // Reconstruct independent rows for self-test and offline scalar comparison.
    internal void Expand(ReadOnlySpan<float> packed, Span<float> rows)
    {
        const int state = CombatPolicyNetwork.StateWidth, action = CombatPolicyNetwork.ActionWidth;
        const int width = CombatPolicyNetwork.Inputs;
        int count = rows.Length / width;
        if (rows.Length % width != 0 || packed.Length != InputLength(count))
            throw new ArgumentException("Invalid packed policy input.");
        int start = 0;
        ReadOnlySpan<int> ends = [End1, End2, End3, count];
        foreach (int end in ends)
        {
            if (end == start) break;
            int length = (end - start) * action;
            PressureDeviceSession.PackPolicy(packed[..state], packed.Slice(state, length),
                rows.Slice(start * width, (end - start) * width));
            packed = packed[(state + length)..];
            start = end;
        }
    }
}

internal interface INetworkDevice
{
    void Infer(NetworkKind kind, ReadOnlySpan<float> rows, Span<float> scores, bool checkGuard = false,
        PolicySegments parents = default);
}

internal enum PressureDeviceState { Created, Initializing, Ready, Draining, Disposed, Failed }

internal sealed class PressureDeviceSession(Func<IPressureDevice> create) : IDisposable
{
    private const int Capacity = PolicySegments.MaxParents, MaxRows = 8192;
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
        internal NetworkKind Kind;
        internal float[]? Features;
        internal float[] Scores = [];
        internal int Count => Scores.Length / Kind.Outputs();
        internal int FeatureCount => Kind == NetworkKind.Policy ? PolicySegments.Length(Count, 1) : Count * Kind.Inputs();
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
        => DispatchRows(NetworkKind.Value, rows, output, timeoutMs, auto, benchmark);

    internal bool DispatchChoices(ReadOnlySpan<float> rows, Span<float> output, int timeoutMs,
        PressureBenchmark? auto = null, bool benchmark = false)
        => DispatchRows(NetworkKind.Choice, rows, output, timeoutMs, auto, benchmark);

    private bool DispatchRows(NetworkKind kind, ReadOnlySpan<float> rows, Span<float> output, int timeoutMs,
        PressureBenchmark? auto, bool benchmark)
    {
        int width = kind.Inputs();
        int count = rows.Length / width;
        if (rows.Length % width != 0 || output.Length != count * kind.Outputs())
            throw new ArgumentException($"Invalid {kind} dispatch dimensions.");
        if (state != PressureDeviceState.Ready || count is < 1 or > MaxRows ||
            auto != null && count < kind.MinQueuedRows()) return false;
        var job = NetworkJob(kind, count, timeoutMs, auto, benchmark);
        rows.CopyTo(job.Features);
        return Dispatch(job, output);
    }

    internal bool DispatchPolicy(ReadOnlySpan<float> parent, ReadOnlySpan<float> actions, Span<float> output,
        int timeoutMs, PressureBenchmark? auto = null, bool benchmark = false)
    {
        int count = output.Length;
        if (parent.Length != CombatPolicyNetwork.StateWidth || actions.Length != checked(count * CombatPolicyNetwork.ActionWidth))
            throw new ArgumentException("Invalid policy dispatch dimensions.");
        if (state != PressureDeviceState.Ready || count is < 1 or > MaxRows ||
            auto != null && count < CombatPolicyNetwork.MinQueuedRows) return false;
        var job = NetworkJob(NetworkKind.Policy, count, timeoutMs, auto, benchmark);
        WritePolicySegment(parent, actions, job.Features);
        return Dispatch(job, output);
    }

    internal static void WritePolicySegment(ReadOnlySpan<float> parent, ReadOnlySpan<float> actions, Span<float> destination)
    {
        parent.CopyTo(destination);
        actions.CopyTo(destination[parent.Length..]);
    }

    internal static void PackPolicy(ReadOnlySpan<float> parent, ReadOnlySpan<float> actions, Span<float> rows)
    {
        const int width = CombatPolicyNetwork.ActionWidth;
        for (int i = 0; i < actions.Length; i += width)
        {
            parent.CopyTo(rows);
            actions.Slice(i, width).CopyTo(rows[parent.Length..]);
            rows = rows[CombatPolicyNetwork.Inputs..];
        }
    }

    private Job NetworkJob(NetworkKind kind, int count, int timeoutMs, PressureBenchmark? auto, bool benchmark)
        => new(Volatile.Read(ref generation), timeoutMs)
        {
            Kind = kind, Auto = auto, Benchmark = benchmark,
            Scores = new float[count * kind.Outputs()],
            Features = ArrayPool<float>.Shared.Rent(kind == NetworkKind.Policy
                ? PolicySegments.Length(count, 1) : count * kind.Inputs())
        };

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
            if (device is INetworkDevice network)
                foreach (var kind in Enum.GetValues<NetworkKind>())
                {
                    foreach (int n in new[] { 65, kind.AutoThreshold(), 2048 })
                    {
                        if (state != PressureDeviceState.Initializing) return;
                        var rows = HardwareAcceleration.NetworkFixture(kind, n);
                        var scores = new float[n * kind.Outputs()];
                        Array.Fill(scores, float.NaN);
                        network.Infer(kind, rows, scores, checkGuard: true);
                        CheckScores(kind, scores);
                        HardwareAcceleration.VerifyNetwork(kind, rows, scores, gpu: true);
                        if (kind == NetworkKind.Policy && n == 65)
                        {
                            // Uneven tails must stop at each parent, not just at the last row.
                            var parents = new PolicySegments(2, 19, 44);
                            var packed = rows.AsSpan(0, parents.InputLength(n));
                            Array.Fill(scores, float.NaN);
                            network.Infer(kind, packed, scores, checkGuard: true, parents: parents);
                            CheckScores(kind, scores);
                            var expanded = new float[rows.Length];
                            parents.Expand(packed, expanded);
                            HardwareAcceleration.VerifyPolicy(expanded, scores, gpu: true);
                        }
                    }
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
                else if (device is INetworkDevice values && (first.Auto == null || first.Auto.UseGpu(first.Kind, count)))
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
            {
                // P,V,P,V becomes two dispatches. Preserve the order of the
                // unmatched cohort; benchmarks and pressure jobs are barriers.
                bool barrier = false;
                for (int pending = queue.Count; pending > 0; pending--)
                {
                    var next = queue.Dequeue();
                    barrier |= next.Pressure != null || next.Benchmark || !ReferenceEquals(next.Auto, first.Auto);
                    if (barrier || next.Kind != first.Kind || count + next.Count > MaxRows)
                        queue.Enqueue(next);
                    else
                    {
                        count += next.Count;
                        active[activeCount++] = next;
                    }
                }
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

    private void Infer(INetworkDevice device, int count)
    {
        var kind = active[0].Kind;
        bool policy = kind == NetworkKind.Policy;
        if (activeCount == 1)
        {
            var job = active[0];
            device.Infer(kind, job.Features.AsSpan(0, job.FeatureCount), job.Scores,
                parents: policy ? PolicySegments.Single(count) : default);
            CheckScores(kind, job.Scores);
            return;
        }
        int length = policy ? PolicySegments.Length(count, activeCount) : count * kind.Inputs();
        int outputCount = count * kind.Outputs();
        var rows = ArrayPool<float>.Shared.Rent(length);
        var output = ArrayPool<float>.Shared.Rent(outputCount);
        try
        {
            Span<int> ends = stackalloc int[Capacity];
            ends.Fill(count);
            int offset = 0, total = 0;
            for (int i = 0; i < activeCount; ++i)
            {
                var job = active[i];
                job.Features.AsSpan(0, job.FeatureCount).CopyTo(rows.AsSpan(offset));
                offset += job.FeatureCount;
                total += job.Count;
                ends[i] = total;
            }
            var scores = output.AsSpan(0, outputCount);
            device.Infer(kind, rows.AsSpan(0, offset), scores,
                parents: policy ? new PolicySegments(ends[0], ends[1], ends[2]) : default);
            CheckScores(kind, scores);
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

    private static void CheckScores(NetworkKind kind, ReadOnlySpan<float> scores)
    {
        for (int i = 0; i < scores.Length; ++i)
            if (!float.IsFinite(scores[i]))
                throw new InvalidDataException($"Invalid GPU {kind} outputs at {i / kind.Outputs()}");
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
