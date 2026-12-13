using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver;

internal static class CombatPolicyGuidance
{
    internal const int MinimumActions = 6;

    internal static int Width(byte visit, int available)
        => visit switch { 0 => 4, 1 => 7, 2 => 12, _ => available };

    internal static float Bias(float score) => 2 * score / (1 + Math.Abs(score));

    // The best completion inherits the action's score, independent of how
    // many outcomes a reveal or discard expands into.
    internal static float WithChoice(float prior, float choice, float best)
        => prior + Bias(choice - best);

    // Damage estimates can miss lethal multi-hits, upgrades or trigger effects.
    // Preserve all attacks, damaging sources, powers and emergency defenses.
    internal static bool Protected(CardType? type, bool requiresChoice, bool requiredPotion,
        bool threatened, ReadOnlySpan<float> action)
        => type is CardType.Power or CardType.Attack || requiresChoice
            || action[6] > 0 || action[15] > 0
            || threatened && action[7] > 0
            || !type.HasValue && (action[19] >= 1 || requiredPotion);
}
