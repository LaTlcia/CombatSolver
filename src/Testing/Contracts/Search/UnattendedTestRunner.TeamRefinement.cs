using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamRefinementAsync(CombatState combat)
    {
        combat.Enemies.Single().SetCurrentHpInternal(26);
        var root = TeamDecisionRoot.Capture(combat);
        var exact = TeamOpeningOracle(root, phaseLimit: 2, victoryOnly: true);
        var updates = new List<TeamSearchResult>();
        var options = new TeamSearchOptions();
        var resumed = await Task.Run(() => TeamAdviceSearch.SearchConfigured(root, 500, TimeSpan.FromSeconds(5),
            default, updates.Add, 53, options, exact.Actions, 16));
        if (updates.Count == 0 || updates[0].RestoredSteps == 0 || updates[0].Transitions != 0 ||
            !resumed.Won || resumed.WinningRouteRepairs == 0 || TeamAdviceSearch.Compare(resumed, exact) > 0)
            throw new InvalidOperationException("A verified all-survivor route was not immediately retained and refined.");
        AssertTeamReplay(root, resumed);
        if (resumed.RefinementRestarts < 2 || resumed.LastSeed != SearchSeedSequence.Advance(53, 8 + resumed.RefinementRestarts - 1)
            || updates.Zip(updates.Skip(1)).Any(pair => TeamAdviceSearch.Compare(pair.First, pair.Second) < 0)
            || resumed.Boundary != null || resumed.BoundaryKind != TeamBoundaryKind.None)
            throw new InvalidOperationException($"Refinement lost its independent seed range or published win: {resumed.RefinementRestarts}/{resumed.LastSeed}/{resumed.Rollouts}/{resumed.Boundary}.");
        var empty = TeamAdviceSearch.Search(root, 0, TimeSpan.FromSeconds(1), default);
        if (empty.BoundaryKind != TeamBoundaryKind.BudgetExhausted || empty.Exploration.BudgetExhausted != 1)
            throw new InvalidOperationException("Empty budget was reported as unsupported.");
        var invalid = (TeamAction[])exact.Actions.Clone();
        invalid[0] = invalid[0] with { ActorId = ulong.MaxValue };
        var rejected = await Task.Run(() => TeamAdviceSearch.SearchConfigured(root, 120, TimeSpan.FromSeconds(5),
            default, null, 53, options with { MaxPhases = 1, MaxActionsPerSeat = 1 }, invalid, 16));
        if (rejected.RestoredSteps != 0 || rejected.ActionLimitHits + rejected.PhaseLimitHits == 0)
            throw new InvalidOperationException("Invalid warm route accepted or configured depth and action limits ignored.");
        _completedChecks.Add($"TeamRefinement:restored={resumed.RestoredSteps}:repairs={resumed.WinningRouteRepairs}:" +
            $"refineRestarts={resumed.RefinementRestarts}:lastSeed={resumed.LastSeed}:rejectedWrongSeat:limits={rejected.ActionLimitHits}/{rejected.PhaseLimitHits}");
    }
}
