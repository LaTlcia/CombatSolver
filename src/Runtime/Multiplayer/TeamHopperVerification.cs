namespace CombatSolver;

internal static class TeamHopperVerification
{
    // Cross-lane candidates may contain costs for a different route from the recommendation.
    // Re-execute each newly competitive witness on the independent root before publishing its cost.
    internal static TeamHopperRoutes? Merge(TeamHopperRoutes? known, TeamHopperRoutes? proposal,
        TeamDecisionRoot root, TeamSearchOptions options, CancellationToken token)
    {
        if (proposal == null || !options.HopperRecoveryHpAllowance.HasValue || root.NativeRoot?.HopperForecast == null)
            return known;
        Check(proposal.Recovery, false);
        Check(proposal.Escape, true);
        return known;

        void Check(TeamHopperWitness? route, bool lost)
        {
            if (route == null || !TeamHopperRoutes.Improves(known, proposal.Deaths, lost, route.Loss) ||
                !TeamPotionPolicy.AllowsResult(options.PotionDirectives, route.Actions, true)) return;
            HopperTheftForecast? actual = null;
            if (TeamPotionSearch.TryReplayDetailed(root, route.Actions, out var members, out bool won, out bool terminal,
                    token, forecast => actual = forecast) && won && terminal && actual != null &&
                TeamHopperRoutes.Lost(actual) == lost && members.Count(m => m.HpAfter <= 0) == proposal.Deaths &&
                members.Sum(m => m.HpLost) == route.Loss)
                known = TeamHopperRoutes.Add(known, proposal.Deaths, lost, route);
        }
    }
}
