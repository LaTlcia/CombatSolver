using System.Runtime.Loader;
using System.Diagnostics;
using Godot;

namespace CombatSolver;

internal enum HardwareMode { Auto, ForceGpu, CpuSimd }
internal sealed record PressureTimings(int Count, double CpuMs, double? GpuMs);
internal sealed record PressureBenchmark(PressureTimings Small, PressureTimings Large,
    PressureTimings ValueSmall, PressureTimings ValueLarge, PressureTimings PolicySmall, PressureTimings PolicyLarge,
    PressureTimings ChoiceSmall, PressureTimings ChoiceLarge)
{
    internal bool UseGpu(NetworkKind kind, int count)
    {
        if (count < kind.AutoThreshold()) return false;
        var (small, large) = kind switch
        {
            NetworkKind.Value => (ValueSmall, ValueLarge),
            NetworkKind.Policy => (PolicySmall, PolicyLarge),
            NetworkKind.Choice => (ChoiceSmall, ChoiceLarge),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var test = count >= large.Count ? large : small;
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
    private static long gpuBatches, cpuBatches, valueGpuBatches, policyGpuBatches, choiceGpuBatches;
    internal static string Adapter => session?.Adapter ?? adapter;
    internal static string Status => session?.State.ToString() ?? "CPU";
    internal static PressureBenchmark? LastTest => Volatile.Read(ref benchmark);
    internal static long GpuBatches => Interlocked.Read(ref gpuBatches);
    internal static long CpuBatches => Interlocked.Read(ref cpuBatches);
    internal static long ValueGpuBatches => Interlocked.Read(ref valueGpuBatches);
    internal static long PolicyGpuBatches => Interlocked.Read(ref policyGpuBatches);
    internal static long ChoiceGpuBatches => Interlocked.Read(ref choiceGpuBatches);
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
        CombatPolicyNetwork.Host = TryPolicy;
        CombatChoiceNetwork.Host = TryChoices;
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

    internal static float[] ValueFixture(int count) => NetworkFixture(NetworkKind.Value, count);

    internal static float[] NetworkFixture(NetworkKind kind, int count)
    {
        var rows = new float[checked(count * kind.Inputs())];
        var random = new Random(1049);
        for (int i = 0; i < rows.Length; ++i) rows[i] = 6 * random.NextSingle() - 3;
        return rows;
    }

    internal static void VerifyValues(ReadOnlySpan<float> rows, ReadOnlySpan<float> scores, bool gpu = false)
        => VerifyNetwork(NetworkKind.Value, rows, scores, gpu);

    internal static void VerifyPolicy(ReadOnlySpan<float> rows, ReadOnlySpan<float> scores, bool gpu = false)
        => VerifyNetwork(NetworkKind.Policy, rows, scores, gpu);

    // Drivers may fuse FP32 operations. CPU SIMD must match the row-major
    // scalar implementation exactly, including both unbounded value heads.
    internal static void VerifyNetwork(NetworkKind kind, ReadOnlySpan<float> rows, ReadOnlySpan<float> scores,
        bool gpu = false)
    {
        int width = kind.Inputs();
        if (rows.Length % width != 0 || scores.Length != kind.Outputs() * (rows.Length / width))
            throw new ArgumentException($"Invalid {kind} self-test dimensions");
        float tolerance = gpu ? 1e-4f : 0f;
        var expected = new float[scores.Length];
        if (kind == NetworkKind.Value) CombatValueNetwork.Scalar(rows, expected);
        else for (int i = 0; i < expected.Length; ++i)
        {
            var row = rows.Slice(i * width, width);
            expected[i] = kind == NetworkKind.Policy ? CombatPolicyNetwork.Scalar(row) : CombatChoiceNetwork.Scalar(row);
        }
        for (int i = 0; i < expected.Length; ++i)
            if (!float.IsFinite(scores[i]) || !float.IsFinite(expected[i]) || MathF.Abs(scores[i] - expected[i]) > tolerance ||
                !gpu && BitConverter.SingleToInt32Bits(scores[i]) != BitConverter.SingleToInt32Bits(expected[i]))
                throw new InvalidDataException($"{kind} network mismatch at {i}: {scores[i]} vs {expected[i]} (tolerance {tolerance})");
    }

    private static PressureDeviceSession? SelectDevice(NetworkKind kind, int count, out PressureBenchmark? auto)
    {
        auto = null;
        var choice = (HardwareMode)Volatile.Read(ref mode);
        if (choice == HardwareMode.CpuSimd || session is not { } device ||
            System.Environment.CurrentManagedThreadId == mainThread) return null;
        // Cold Auto must not start the driver for a small parent. Once tested,
        // concurrent 128+ row jobs may reach the measured threshold together.
        int threshold = kind.AutoThreshold();
        if (choice == HardwareMode.Auto && count < threshold &&
            (count < kind.MinQueuedRows() || device.State != PressureDeviceState.Ready ||
             SearchWorkScheduler.ActiveLanes < 2)) return null;
        if (device.State == PressureDeviceState.Created) _ = TestAsync();
        if (device.State != PressureDeviceState.Ready || LastTest is not { } benchmark) return null;
        if (choice == HardwareMode.Auto)
        {
            if (!benchmark.UseGpu(kind, count) && (SearchWorkScheduler.ActiveLanes < 2 ||
                !benchmark.UseGpu(kind, Math.Max(count, threshold)) && !benchmark.UseGpu(kind, 2048))) return null;
            auto = benchmark;
        }
        return device;
    }

    private static bool TryInfer(ReadOnlySpan<float> rows, Span<float> output)
    {
        var device = SelectDevice(NetworkKind.Value, rows.Length / CombatValueNetwork.Inputs, out var auto);
        if (device == null || !device.DispatchValues(rows, output, 16, auto)) return false;
        Interlocked.Increment(ref valueGpuBatches);
        return true;
    }

    private static bool TryPolicy(ReadOnlySpan<float> state, ReadOnlySpan<float> actions, Span<float> output)
    {
        var device = SelectDevice(NetworkKind.Policy, output.Length, out var auto);
        if (device == null || !device.DispatchPolicy(state, actions, output, 16, auto)) return false;
        Interlocked.Increment(ref policyGpuBatches);
        return true;
    }

    private static bool TryChoices(ReadOnlySpan<float> rows, Span<float> output)
    {
        var device = SelectDevice(NetworkKind.Choice, output.Length, out var auto);
        if (device == null || !device.DispatchChoices(rows, output, 16, auto)) return false;
        Interlocked.Increment(ref choiceGpuBatches);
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
                    MeasureNetwork(NetworkKind.Value, NetworkKind.Value.AutoThreshold(), device), MeasureNetwork(NetworkKind.Value, 2048, device),
                    MeasureNetwork(NetworkKind.Policy, NetworkKind.Policy.AutoThreshold(), device), MeasureNetwork(NetworkKind.Policy, 2048, device),
                    MeasureNetwork(NetworkKind.Choice, NetworkKind.Choice.AutoThreshold(), device), MeasureNetwork(NetworkKind.Choice, 2048, device));
                lock (Gate)
                {
                    if (session != device) return result;
                    Volatile.Write(ref benchmark, result);
                }
                Entry.Logger?.Info($"[CombatSolver/Compute] mode={(HardwareMode)mode} adapter={Adapter} selftest={Status} pressure512={result.Small} pressure2048={result.Large} value512={result.ValueSmall} value2048={result.ValueLarge} policy1024={result.PolicySmall} policy2048={result.PolicyLarge} choice1024={result.ChoiceSmall} choice2048={result.ChoiceLarge} gpuBatches={GpuBatches} cpuBatches={CpuBatches} valueGpu={ValueGpuBatches} valueCpu={CombatValueNetwork.CpuBatches} policyGpu={PolicyGpuBatches} policyCpu={CombatPolicyNetwork.CpuBatches} choiceGpu={ChoiceGpuBatches} choiceCpu={CombatChoiceNetwork.CpuBatches} merged={MergedDispatches} failure={Failure} workers={WorkerActivity.Latest}");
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

    private static PressureTimings MeasureNetwork(NetworkKind kind, int n, PressureDeviceSession? device)
    {
        bool policy = kind == NetworkKind.Policy;
        var rows = NetworkFixture(kind, n);
        var scores = new float[n * kind.Outputs()];
        // One parent per batch: compare against the shared state tower, not
        // an artificially expensive per-action projection on the CPU.
        var state = policy ? rows.AsSpan(0, CombatPolicyNetwork.StateWidth).ToArray() : [];
        var actions = policy ? rows.AsSpan(state.Length, n * CombatPolicyNetwork.ActionWidth).ToArray() : [];
        if (policy) PressureDeviceSession.PackPolicy(state, actions, rows);
        double[] cpu = new double[5], gpu = new double[5];
        bool available = device?.State == PressureDeviceState.Ready;
        for (int i = -1; i < cpu.Length; ++i)
        {
            long t = Stopwatch.GetTimestamp();
            if (policy) CombatPolicyNetwork.Simd(state, actions, scores);
            else if (kind == NetworkKind.Choice) CombatChoiceNetwork.Simd(rows, scores);
            else CombatValueNetwork.Simd(rows, scores);
            double elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            if (i >= 0) cpu[i] = elapsed;
            VerifyNetwork(kind, rows, scores);
            if (!available) continue;
            Array.Fill(scores, float.NaN);
            t = Stopwatch.GetTimestamp();
            available = kind switch
            {
                NetworkKind.Policy => device!.DispatchPolicy(state, actions, scores, 250, benchmark: true),
                NetworkKind.Choice => device!.DispatchChoices(rows, scores, 250, benchmark: true),
                _ => device!.DispatchValues(rows, scores, 250, benchmark: true)
            };
            elapsed = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            if (available)
            {
                try
                {
                    VerifyNetwork(kind, rows, scores, gpu: true);
                }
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
            CombatPolicyNetwork.Host = null;
            CombatChoiceNetwork.Host = null;
            previous = session;
            session = null;
            runningTest = null;
            Volatile.Write(ref benchmark, null);
        }
        previous?.Dispose();
    }
}
