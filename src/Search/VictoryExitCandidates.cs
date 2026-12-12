namespace CombatSolver;

// Carries only immutable action descriptions, never the simulator, its model objects or a live search node.
internal sealed record VictoryExitCandidate(int KillTurn, int? KillHp, PlanCardChoice[] OpeningChoices, PlanAction[] Actions)
{
    internal static VictoryExitCandidate FromNode(SearchNode node) =>
        new(node.Snapshot.CombatEndedTurn!.Value, node.Snapshot.PlayerHp, node.GetTurnSetupChoices().ToArray(), node.Actions.ToArray());

    internal static VictoryExitCandidate FromResult(SolverResult result) =>
        new(result.CombatEndedTurn!.Value, result.Snapshot.PlayerHp,
            result.ReusedFromTurn.HasValue ? [] : result.TurnSetupChoices.ToArray(),
            result.BestNode.Actions.Where(a => a.Turn >= result.StartTurnNumber).ToArray());
}

internal sealed class VictoryExitCandidates(Action<VictoryExitCandidate> offer)
{
    internal const int Limit = 4;
    private readonly object _gate = new();
    private readonly HashSet<StateFingerprint> _observed = [];
    private int _withoutPotions, _withPotions;
    private volatile bool _limitReached;
    internal bool LimitReached => _limitReached;

    internal void Consider(SearchNode node)
    {
        if (node.Snapshot.HasRisk) return;
        // Leave room for both conserving and spending potions even when a search first visits
        // many different turn/RNG states with the same broad resource outcome.
        lock (_gate)
        {
            if (_observed.Contains(node.Snapshot.StateKey)) return;
            ref int count = ref (node.PotionCount == 0 ? ref _withoutPotions : ref _withPotions);
            if (count >= Limit / 2) { _limitReached = true; return; }
            _observed.Add(node.Snapshot.StateKey);
            count++;
        }
        offer(VictoryExitCandidate.FromNode(node));
    }
}
