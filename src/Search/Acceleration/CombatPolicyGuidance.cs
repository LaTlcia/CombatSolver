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

    // One parent projection per active seat. Candidate rows refer to physical
    // slots in that seat's frozen hand/belt, before any simulator has forked.
    internal static int RankTeam(TeamNativePotionBranch branch, List<TeamPlay> plays,
        int visit, bool widen, TeamPotionDirective[] forced, ReadOnlySpan<float> state)
    {
        const int width = CombatPolicyFeatures.ActionWidth;
        var sim = branch.Simulator;
        var actor = plays[0].Actor;
        var pc = sim.State.GetPlayerCombatState(actor);
        int count = plays.Count;
        Span<float> rows = count <= 64 ? stackalloc float[count * width] : new float[count * width];
        Span<float> scores = count <= 64 ? stackalloc float[count] : new float[count];
        bool select = widen && count >= MinimumActions && visit < 3;
        var combat = (SimulatedCombatState)sim.State.CombatState;
        for (int i = 0; i < count; i++)
        {
            var play = plays[i];
            int slot = play.Action.Slot!.Value;
            bool drink = play.Action.Kind == "Potion";
            var card = drink ? null : pc.Hand.Cards[slot];
            var potion = drink ? combat.GetPotionAtSlot(actor, slot) : null;
            var beneficiary = play.Target?.Player ?? actor;
            var row = rows.Slice(i * width, width);
            CombatPolicyFeatures.WriteAction(sim, actor, card?.Preview, potion, play.Target,
                play.EnergyCost, play.StarCost, null, row);
            if (beneficiary != actor && !branch.CanAct(beneficiary))
            {
                if (row[22] != 0) row[4] = 0;
                row[29] = 0;
                row[30] = 0;
            }
            if (!select) continue;
            bool required = false;
            if (drink)
                foreach (var rule in forced)
                    required |= rule.Matches(actor.NetId, slot, play.Action.ItemId);
            // Never defer a possible kill, block, reveal or directed potion.
            // Widen the actual prompt separately. An action prior cannot
            // evaluate a reveal that has not happened yet.
            bool prompts = card != null ? CardChoiceSupport.GetPotentialEffect(sim, card) != null
                : potion != null && PotionChoiceSupport.RequiresChoice(potion);
            plays[i] = play with { Protected = Protected(card?.Preview.Type, prompts, required, true, row) };
        }
        CombatPolicyNetwork.Evaluate(state, rows, scores);
        for (int i = 0; i < count; i++) plays[i] = plays[i] with { Order = i, Prior = scores[i] };
        // Small batches still get the prior but preserve native iteration
        // order, including which simultaneous seat reaches a prompt first.
        if (count < MinimumActions) return count;
        plays.Sort(static (a, b) => a.Prior != b.Prior ? b.Prior.CompareTo(a.Prior) : a.Order.CompareTo(b.Order));
        if (!select) return count;
        int keep = Math.Min(count, Width((byte)visit, count));
        bool cardKept = false;
        for (int i = 0; i < count; i++)
        {
            var play = plays[i];
            bool card = play.Action.Kind == "Card";
            if (i >= keep && (play.Protected || card && !cardKept)) plays[keep++] = play;
            cardKept |= card;
        }
        return keep;
    }
}
