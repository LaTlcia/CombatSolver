namespace CombatSolver;

internal static class CombatChoiceGuidance
{
    // Configured by an offline experiment before starting any lanes.
    internal static bool DisableForEvaluation { get; set; }

    internal static float Bias(ReadOnlySpan<float> features)
    {
        float score = CombatChoiceNetwork.Score(features);
        return score / (1 + MathF.Abs(score));
    }
}
