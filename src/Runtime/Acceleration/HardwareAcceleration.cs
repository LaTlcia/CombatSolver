using System.Runtime.Loader;
using System.Diagnostics;
using Godot;

namespace CombatSolver;

internal enum HardwareMode { Auto, ForceGpu, CpuSimd }
internal sealed record PressureTimings(int Count, double CpuMs, double? GpuMs);
internal sealed record PressureBenchmark(PressureTimings Small, PressureTimings Large,
    PressureTimings ValueSmall, PressureTimings ValueLarge)
{
    internal bool UseValueGpu(int count)
    {
        var test = count >= ValueLarge.Count ? ValueLarge : ValueSmall;
        return count >= test.Count && test.GpuMs is double gpu && gpu < test.CpuMs;
    }
}

internal static class HardwareAcceleration
{
    private static readonly object Gate = new();
    private static int mainThread, mode;
    private static string adapter = "";
    private static volatile PressureDeviceSession? session;
    private static PressureBenchmark? benchmark;
    private static Task<PressureBenchmark>? runningTest;
    private static int[][]? observed;
    private static long gpuBatches, cpuBatches, valueGpuBatches;
    internal static string Adapter => session?.Adapter ?? adapter;
    internal static string Status => session?.State.ToString() ?? "CPU";
    internal static PressureBenchmark? LastTest => Volatile.Read(ref benchmark);
    internal static long GpuBatches => Interlocked.Read(ref gpuBatches);
    internal static long CpuBatches => Interlocked.Read(ref cpuBatches);
    internal static long ValueGpuBatches => Interlocked.Read(ref valueGpuBatches);
    internal static long MergedDispatches => session?.MergedDispatches ?? 0;
    internal static string? Failure => session?.Failure;
    internal static void Initialize()
    {
        Shutdown();
        mainThread = System.Environment.CurrentManagedThreadId;
        SetMode(SolverSettings.Current.HardwareAcceleration);
        if (!Entry.IsPreCombatWorker && DisplayServer.GetName() != "headless")
        {
            adapter = RenderingServer.GetVideoAdapterName();
            if (RenderingServer.GetCurrentRenderingMethod() != "gl_compatibility")
                session = new(static () => new LocalPressureDevice());
        }
        if (AssemblyLoadContext.GetLoadContext(typeof(HardwareAcceleration).Assembly) is { } context)
            context.Unloading += OnUnload;
        CandidatePressure.Host = Evaluate;
        CombatValueNetwork.Host = TryInfer;
    }

    internal static void SetMode(HardwareMode value) => Volatile.Write(ref mode, (int)value);

    // Captured from branch snapshots only. Keep compact values, never game objects.
    private static void Capture(PressureBatch b)
    {
        if (Volatile.Read(ref observed) != null || b.Count < 2) return;
        int n = Math.Min(128, b.Count);
        int[][] rows = new int[n][];
        for (int i = 0; i < n; ++i)
            rows[i] = [(int)b.Features[i], (int)b.Features[b.Stride+i], (int)b.Features[2*b.Stride+i], (int)b.Features[3*b.Stride+i]];
        Interlocked.CompareExchange(ref observed, rows, null);
    }

    internal static PressureBatch Fixture(int count, bool tail = false)
    {
        // P1/P2/P3 from the captured Sandpit regression, and the three 7-damage eruption seats.
        int[][] rows = Volatile.Read(ref observed) ?? [[54,0,0,0],[47,0,0,0],[14,0,0,6],[80,0,7,0],[80,3,7,0],[2,0,7,0]];
        var batch = new PressureBatch(count);
        for (int i = 0; i < count; i++)
        {
            var row = rows[i % rows.Length];
            if (tail) batch.Add(i * 31 % 2053, i * 7 % 43, i * 57 % 2049, i * 19 % 131 - 65);
            else batch.Add(row[0], row[1], row[2], row[3]);
        }
        return batch;
    }

    internal static void Verify(PressureBatch b)
    {
        for (int i = 0; i < b.Count; i++)
            if (b.Scores[i] != CandidatePressure.Scalar(b, i))
                throw new InvalidDataException($"Candidate score mismatch at {i}: {b.Scores[i]} vs {CandidatePressure.Scalar(b,i)}");
    }

    internal static float[] ValueFixture(int count)
    {
        var rows = new float[checked(count * CombatValueNetwork.Inputs)];
        var random = new Random(1049);
        for (int i = 0; i < rows.Length; ++i) rows[i] = 6 * random.NextSingle() - 3;
        return rows;
    }

    // A GPU may fuse the 64- and 32-term FP32 dot products. CPU SIMD uses scalar order.
    internal static void VerifyValues(ReadOnlySpan<float> rows, ReadOnlySpan<float> scores, bool gpu = false)
    {
        float tolerance = gpu ? 1e-4f : 0f;
        var expected = new float[scores.Length];
        CombatValueNetwork.Scalar(rows, expected);
        for (int i = 0; i < expected.Length; ++i)
            if (!float.IsFinite(scores[i]) || !float.IsFinite(expected[i]) || MathF.Abs(scores[i] - expected[i]) > tolerance)
                throw new InvalidDataException($"Value network mismatch at {i}: {scores[i]} vs {expected[i]} (tolerance {tolerance})");
    }

    private static bool TryInfer(ReadOnlySpan<float> rows, Span<float> output)
    {
        var choice = (HardwareMode)Volatile.Read(ref mode);
        if (choice == HardwareMode.CpuSimd || session is not { } device ||
            System.Environment.CurrentManagedThreadId == mainThread) return false;
        int count = rows.Length / CombatValueNetwork.Inputs;
        bool auto = choice == HardwareMode.Auto;
        if (auto && count < 512 && SearchWorkScheduler.ActiveLanes < 2) return false;
        if (device.State == PressureDeviceState.Created) _ = TestAsync();
        if (device.State != PressureDeviceState.Ready || LastTest is not { } benchmark) return false;
        if (auto && !benchmark.UseValueGpu(Math.Max(count, 512)) && !benchmark.UseValueGpu(2048)) return false;
        if (!device.DispatchValues(rows, output, 16, auto ? benchmark : null)) return false;
        Interlocked.Increment(ref valueGpuBatches);
        return true;
    }

    private static void Evaluate(PressureBatch b)
    {
        var choice = (HardwareMode)Volatile.Read(ref mode);
        if (choice != HardwareMode.CpuSimd && session is { } device &&
            System.Environment.CurrentManagedThreadId != mainThread &&
            (b.Count >= 512 || b.Count >= CombatValueNetwork.MinQueuedRows && choice == HardwareMode.ForceGpu))
        {
            if (device.State == PressureDeviceState.Created)
            {
                Capture(b);
                _ = TestAsync();
            }
            var timing = b.Count >= 2048 ? LastTest?.Large : LastTest?.Small;
            if ((choice == HardwareMode.ForceGpu || timing?.GpuMs is double gpu && gpu < timing.CpuMs)
                && device.Dispatch(b, 16))
            {
                Interlocked.Increment(ref gpuBatches);
                return;
            }
        }
        CandidatePressure.Simd(b);
        Interlocked.Increment(ref cpuBatches);
    }

    internal static Task<PressureBenchmark> TestAsync()
    {
        lock (Gate)
        {
            if (runningTest is { IsCompleted: false }) return runningTest;
            var device = session;
            device?.Start();
            return runningTest = Task.Run(() =>
            {
                if (device != null) device.WaitReady(3000);
                var result = new PressureBenchmark(Measure(512, device), Measure(2048, device),
                    MeasureValues(512, device), MeasureValues(2048, device));
                lock (Gate)
                {
                    if (session != device) return result;
                    Volatile.Write(ref benchmark, result);
                }
                Entry.Logger?.Info($"[CombatSolver/Compute] mode={(HardwareMode)mode} adapter={Adapter} selftest={Status} pressure512={result.Small} pressure2048={result.Large} value512={result.ValueSmall} value2048={result.ValueLarge} gpuBatches={GpuBatches} cpuBatches={CpuBatches} valueGpu={ValueGpuBatches} valueCpu={CombatValueNetwork.CpuBatches} merged={MergedDispatches} workers={WorkerActivity.Latest}");
                return result;
            });
        }
    }

    private static PressureTimings Measure(int n, PressureDeviceSession? device)
    {
        using var b = Fixture(n);
        double[] cpu = new double[5], gpu = new double[5];
        bool available = device?.State == PressureDeviceState.Ready;
        for (int i = -1; i < cpu.Length; i++)
        {
            long t = Stopwatch.GetTimestamp();
            CandidatePressure.Simd(b);
            double elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            if (i >= 0) cpu[i] = elapsed;
            Verify(b);
            if (!available) continue;
            t = Stopwatch.GetTimestamp();
            available = device!.Dispatch(b, 250);
            elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            if (available)
            {
                try { Verify(b); }
                catch (InvalidDataException ex)
                {
                    device.Fail(ex.Message);
                    available = false;
                }
                if (i >= 0) gpu[i] = elapsed;
            }
        }
        Array.Sort(cpu);
        Array.Sort(gpu);
        return new(n, cpu[2], available ? gpu[2] : null);
    }

    private static PressureTimings MeasureValues(int n, PressureDeviceSession? device)
    {
        var rows = ValueFixture(n);
        var scores = new float[n * CombatValueNetwork.Outputs];
        double[] cpu = new double[5], gpu = new double[5];
        bool available = device?.State == PressureDeviceState.Ready;
        for (int i = -1; i < cpu.Length; ++i)
        {
            long t = Stopwatch.GetTimestamp();
            CombatValueNetwork.Simd(rows, scores);
            double elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            if (i >= 0) cpu[i] = elapsed;
            VerifyValues(rows, scores);
            if (!available) continue;
            Array.Fill(scores, float.NaN);
            t = Stopwatch.GetTimestamp();
            available = device!.DispatchValues(rows, scores, 250, benchmark: true);
            elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            if (available)
            {
                try { VerifyValues(rows, scores, gpu: true); }
                catch (InvalidDataException ex)
                {
                    device.Fail(ex.Message);
                    available = false;
                }
                if (i >= 0) gpu[i] = elapsed;
            }
        }
        Array.Sort(cpu);
        Array.Sort(gpu);
        return new(n, cpu[2], available ? gpu[2] : null);
    }

    private static void OnUnload(AssemblyLoadContext context) => Shutdown();

    internal static void Shutdown()
    {
        if (AssemblyLoadContext.GetLoadContext(typeof(HardwareAcceleration).Assembly) is { } context)
            context.Unloading -= OnUnload;
        PressureDeviceSession? previous;
        lock (Gate)
        {
            CandidatePressure.Host = null;
            CombatValueNetwork.Host = null;
            previous = session;
            session = null;
            runningTest = null;
            Volatile.Write(ref benchmark, null);
        }
        previous?.Dispose();
    }
}
