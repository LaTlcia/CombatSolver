namespace CombatSolver;

internal sealed record TeamPotionDirective(ulong ActorId, int Slot, string PotionId, SolverPotionDirective Directive)
{
    internal bool Matches(ulong actor, int? slot, string potion)
        => ActorId == actor && Slot == slot && PotionId == potion;
}

internal static class TeamPotionPolicy
{
    // Only explicit player actions are subject to the policy. An automatic Fairy is
    // not a choice made by the solver and cannot satisfy a forced bottle.
    internal static bool AllowsResult(IReadOnlyList<TeamPotionDirective> directives,
        IReadOnlyList<TeamAction> actions, bool terminal)
    {
        foreach (var rule in directives)
        {
            if (rule.Directive == SolverPotionDirective.Smart || !terminal && rule.Directive == SolverPotionDirective.Force)
                continue;
            bool used = actions.Any(a => a.Kind == "Potion" && rule.Matches(a.ActorId, a.Slot, a.ItemId));
            if (used != (rule.Directive == SolverPotionDirective.Force)) return false;
        }
        return true;
    }
}
