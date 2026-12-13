namespace CombatSolver;

internal static class CombatChoiceNetwork
{
    internal const int Inputs = CombatChoiceFeatures.Width, Hidden = 48, Hidden2 = 24, Outputs = 1;
    internal const int MinQueuedRows = 128;
    private static readonly CombatDenseNetwork network = new("Choice", Inputs, Hidden, Hidden2, Outputs);
    internal static ReadOnlySpan<float> Parameters => network.Parameters;
    internal static ReadOnlySpan<float> DeviceParameters => network.DeviceParameters;
    internal delegate bool TryInfer(ReadOnlySpan<float> rows, Span<float> output);
    internal static TryInfer? Host;
    private static long cpuBatches;
    internal static long CpuBatches => Interlocked.Read(ref cpuBatches);

    internal static float Scalar(ReadOnlySpan<float> row)
    {
        Span<float> score = stackalloc float[1];
        network.Scalar(row, score);
        return score[0];
    }

    internal static float Score(ReadOnlySpan<float> features)
    {
        Span<float> score = stackalloc float[1];
        Simd(features, score);
        return score[0];
    }

    internal static void Simd(ReadOnlySpan<float> rows, Span<float> scores)
    {
        network.Validate(rows, scores);
        network.Forward(rows, scores);
    }

    internal static void ScoreBatch(ReadOnlySpan<float> rows, Span<float> scores) => Evaluate(rows, scores);

    internal static void Evaluate(ReadOnlySpan<float> rows, Span<float> scores)
    {
        network.Validate(rows, scores);
        if (rows.IsEmpty) return;
        if (Volatile.Read(ref Host) is { } infer && infer(rows, scores)) return;
        network.Forward(rows, scores);
        Interlocked.Increment(ref cpuBatches);
    }
}
