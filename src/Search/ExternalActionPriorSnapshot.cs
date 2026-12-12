namespace CombatSolver;

// One already ranked root action. Reject ambiguous choice variants or a different physical copy.
internal sealed record ExternalActionPriorSnapshot(int Turn, PlanActionKind Kind, string Id, int Occurrence,
    int Upgrade, uint? Target, int Slot)
{
    internal SearchNode? Match(List<SearchNode> legal)
    {
        SearchNode? match = null;
        foreach (var child in legal)
        {
            var move = child.Action;
            if (move == null || move.Turn != Turn || move.Kind != Kind || move.TargetCombatId != Target) continue;
            if (Kind == PlanActionKind.PlayCard && (move.CardId != Id || move.CardOccurrence != Occurrence || move.CardUpgradeLevel != Upgrade)) continue;
            if (Kind == PlanActionKind.UsePotion && (move.PotionId != Id || move.PotionSlot != Slot)) continue;
            if (match != null || move.Choice != null || move.NestedChoices is { Count: > 0 }
                || move.TurnStartChoices is { Count: > 0 }) return null;
            match = child;
        }
        return match;
    }
}
