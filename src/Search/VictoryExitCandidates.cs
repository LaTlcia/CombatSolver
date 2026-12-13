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

    // Preserve three different objectives across focused setup roots. These
    // witnesses affect native exit verification only, never WinCost or adoption.
    private sealed record Witness(WinCost Cost, VictoryExitCandidate Exit);
    private Witness? _health, _supplies, _tempo;

    internal void KeepOpening(SolverResult result)
    {
        if (result.TurnSetupChoices.Count == 0 || result.CompleteVictoryCost is not { } cost) return;
        lock (_gate)
        {
            Witness? item = null;
            void Keep(ref Witness? best, Func<WinCost, int> price)
            {
                if (best != null && (price(best.Cost) < price(cost) ||
                    price(best.Cost) == price(cost) && best.Cost.CompareTo(cost) <= 0)) return;
                best = item ??= new(cost, VictoryExitCandidate.FromResult(result));
            }
            Keep(ref _health, static c => c.Loss);
            Keep(ref _supplies, static c => c.Resources?.PotionPrice ?? c.Potions);
            Keep(ref _tempo, static c => c.KillTurn);
        }
    }

    internal void FlushOpenings()
    {
        Witness? health, supplies, tempo;
        lock (_gate)
        {
            (health, supplies, tempo) = (_health, _supplies, _tempo);
            _health = _supplies = _tempo = null;
        }
        if (health != null) offer(health.Exit);
        if (supplies != null && supplies != health) offer(supplies.Exit);
        if (tempo != null && tempo != health && tempo != supplies) offer(tempo.Exit);
    }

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
