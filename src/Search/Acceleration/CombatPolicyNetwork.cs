namespace CombatSolver;

// The parent projection excludes ReLU. It stays valid after device dispatch
// for later revealed choices from the same play.
internal static class CombatPolicyNetwork
{
    internal const int StateWidth = CombatPolicyFeatures.StateWidth, ActionWidth = CombatPolicyFeatures.ActionWidth;
    internal const int Hidden = 64, Hidden2 = 32, Inputs = StateWidth + ActionWidth, Outputs = 1;
    internal const int MinQueuedRows = 128;
    private static readonly CombatDenseNetwork network = new("Policy", Inputs, Hidden, Hidden2, Outputs, StateWidth);
    internal static ReadOnlySpan<float> Parameters => network.Parameters;
    internal static ReadOnlySpan<float> DeviceParameters => network.DeviceParameters;
    internal delegate bool TryInfer(ReadOnlySpan<float> state, ReadOnlySpan<float> actions, Span<float> output);
    internal static TryInfer? Host;
    private static long cpuBatches;
    internal static long CpuBatches => Interlocked.Read(ref cpuBatches);

    internal static void Prepare(ReadOnlySpan<float> state, Span<float> hidden)
    {
        if (state.Length != StateWidth || hidden.Length != Hidden || state.Overlaps(hidden))
            throw new ArgumentException("Expected disjoint parent and preactivation.");
        network.Prepare(state, hidden);
    }

    private static void Validate(ReadOnlySpan<float> state, ReadOnlySpan<float> actions, Span<float> output)
    {
        if (state.Length != StateWidth || actions.Length != checked(output.Length * ActionWidth) ||
            state.Overlaps(output) || actions.Overlaps(output))
            throw new ArgumentException("Expected one parent, disjoint action rows and output.");
    }

    internal static void Evaluate(ReadOnlySpan<float> state, ReadOnlySpan<float> actions, Span<float> output,
        Span<float> hidden = default)
    {
        Validate(state, actions, output);
        if (!hidden.IsEmpty)
        {
            if (actions.Overlaps(hidden) || output.Overlaps(hidden))
                throw new ArgumentException("Expected disjoint action rows, output and optional hidden state.");
            Prepare(state, hidden);
        }
        if (output.IsEmpty) return;
        if (Volatile.Read(ref Host) is { } infer && infer(state, actions, output)) return;
        if (hidden.IsEmpty) Simd(state, actions, output);
        else network.Forward(actions, output, hidden);
        Interlocked.Increment(ref cpuBatches);
    }

    internal static void Simd(ReadOnlySpan<float> state, ReadOnlySpan<float> actions, Span<float> output)
    {
        Validate(state, actions, output);
        Span<float> hidden = stackalloc float[Hidden];
        Prepare(state, hidden);
        network.Forward(actions, output, hidden);
    }

    internal static float Scalar(ReadOnlySpan<float> row)
    {
        Span<float> score = stackalloc float[1];
        network.Scalar(row, score);
        return score[0];
    }

    internal static float Score(ReadOnlySpan<float> hidden, ReadOnlySpan<float> action)
    {
        if (hidden.Length != Hidden || action.Length != ActionWidth)
            throw new ArgumentException("Expected one preactivation and one action.");
        Span<float> score = stackalloc float[1];
        network.Forward(action, score, hidden);
        return score[0];
    }
}
