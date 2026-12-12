namespace CombatSolver;

// Compare both choices only within the best survival tier reached at this root.
internal sealed record TeamHopperWitness(int Loss, TeamAction[] Actions);

internal sealed record TeamHopperRoutes(int Deaths, TeamHopperWitness? Recovery, TeamHopperWitness? Escape)
{
    internal static bool Lost(HopperTheftForecast? forecast) =>
        forecast?.Cards.Any(card => card.Stage == TheftStage.EscapedWithCard) == true;

    internal static TeamHopperRoutes? FromRoute(TeamMemberOutcome[] members, HopperTheftForecast? forecast,
        int? allowance, TeamAction[] actions, bool won)
    {
        if (!allowance.HasValue || !won || forecast == null) return null;
        return Add(null, members.Count(m => m.HpAfter <= 0), Lost(forecast), new(members.Sum(m => m.HpLost), actions));
    }

    internal static bool Improves(TeamHopperRoutes? current, int deaths, bool lost, int loss) =>
        current == null || deaths < current.Deaths || deaths == current.Deaths &&
        ((lost ? current.Escape : current.Recovery) is not { } previous || loss < previous.Loss);

    internal static TeamHopperRoutes Add(TeamHopperRoutes? current, int deaths, bool lost, TeamHopperWitness route)
    {
        var tier = current == null || current.Deaths != deaths ? new TeamHopperRoutes(deaths, null, null) : current;
        return lost ? tier with { Escape = route } : tier with { Recovery = route };
    }
}
