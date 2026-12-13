using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // Split the in-process allowance once. A lane never waits for another
    // lane's counters, even when they both find a first victory together.
    private sealed class IlsPolishTrack(int lanes = 1)
    {
        internal const int Limit = 6_144;
        internal readonly int Allowance = Limit / lanes;
        internal int Transitions, Trials, Improvements;
        private SearchNode? reviewed;
        internal bool NeedsReview(SearchNode win) => !ReferenceEquals(reviewed, win) && Transitions < Allowance;

        // Early witnesses should not consume a lane's whole opening budget.
        // Earn a transition per eight ordinary steps, with enough initial
        // credit for a three-card insertion and one full validation replay.
        internal int Available(long work, int actions)
        {
            if (Allowance == Limit) return Allowance - Transitions;
            long earned = Math.Max((work - Transitions) / 8, 2L * (actions + 3L));
            return Math.Max(0, (int)Math.Min(Allowance, earned) - Transitions);
        }

        internal string Summary => $"polish_work={Transitions} polish_trials={Trials} polish_wins={Improvements}";

        internal void Review(CombatBeamSolver solver, SearchNode win, Func<bool> stop,
            Func<SearchNode, bool> before, Action<SearchNode> after, Action<SearchNode> observe)
        {
            if (!NeedsReview(win) || stop() || !solver.EligibleLossWin(win)) return;
            int available = Available(solver._simulatedActionWork!.Total, win.ActionCount);
            if (available < Math.Min(Allowance - Transitions, 2L * (win.ActionCount + 1L))) return;
            reviewed = win;
            solver.PolishIlsWin(this, win, available, stop, before, after, observe);
        }
    }

    private void PolishIlsWin(IlsPolishTrack track, SearchNode win, int available, Func<bool> stop,
        Func<SearchNode, bool> before, Action<SearchNode> after, Action<SearchNode> observe)
    {
        WinCost best = LossWinCost(win);
        if (WinCost.PolicyOptimal(best)) return;
        var cuts = new List<(SearchNode Parent, int Priority)>();
        var omissions = new List<SearchNode?>();
        for (var node = win; node.Parent is { } parent && parent.ActionCount >= _fixedPrefixActions.Count; node = parent)
        {
            if (node.Action is { Kind: PlanActionKind.UsePotion } potion && _potionPolicy == SolverPotionPolicy.Smart
                && _potionStrategy.Resolve(potion.PotionSlot, potion.PotionId) == SolverPotionDirective.Smart)
                omissions.Add(parent);
            if (node.Action?.Kind != PlanActionKind.EndTurn) continue;
            var state = parent.Snapshot;
            if (state.HandCount == 0 || state.Energy <= 0 && state.Stars <= 0 && state.ZeroCostPlayableCount == 0) continue;
            int loss = node.Snapshot.CumulativePlayerHpLost - state.CumulativePlayerHpLost;
            int spare = Math.Min(3, Math.Min(state.HandCount, state.Energy + state.ZeroCostPlayableCount));
            int pending = state.DamageWindow.Pending;
            cuts.Add((parent, loss + spare * 3 + (pending < state.EnemyHp ? Math.Min(8, pending) : 0)));
        }
        if (cuts.Count == 0) return;
        cuts.Sort((a, b) => b.Priority.CompareTo(a.Priority));
        omissions.Add(null); // Also test the original bottle schedule.
        IReadOnlyList<PlanAction> actions = win.Actions;
        IlsOptions options = policy.Ils!;
        SearchReplayWork work = _simulatedActionWork!;
        long start = work.Total;
        long limit = Math.Min(start + available, options.ActionBudget ?? long.MaxValue);
        long slice = limit;
        try
        {
            foreach (var (cut, _) in cuts)
            foreach (var omit in omissions)
            {
                if (work.Total >= limit || stop()) return;
                // A single high-branching hand must leave room for a second
                // timing window and for the other side of the potion decision.
                slice = Math.Min(limit, work.Total + 1_536);
                var anchor = omit != null && omit.ActionCount < cut.ActionCount ? omit : cut;
                if (!CanSpend(anchor.ActionCount) || !before(anchor)) return;
                var cursor = anchor with { Snapshot = ReplayStrict(anchor) };
                try
                {
                    if (cursor.Snapshot.StateKey != anchor.StateKey)
                        throw new InvalidOperationException("Victory polish changed the frozen prefix.");
                    for (int i = anchor.ActionCount; i < cut.ActionCount; i++)
                    {
                        if (i == omit?.ActionCount) continue;
                        var next = Step(cursor, actions[i]);
                        if (next == null) break;
                        cursor.Snapshot.ReleaseSimulator();
                        cursor = next;
                    }
                    after(anchor);
                    if (cursor.ActionCount == cut.ActionCount - (ReferenceEquals(anchor, cut) ? 0 : 1)
                        && !cursor.IsTerminal && cursor.Turn == cut.Turn)
                        Insert(cursor, cut.ActionCount, omit?.ActionCount, 0);
                }
                finally { cursor.Snapshot.ReleaseSimulator(); }
            }
        }
        finally { track.Transitions += checked((int)(work.Total - start)); }

        bool CanSpend(int count) => work.Total + count <= slice && !stop();

        SearchNode? Step(SearchNode parent, PlanAction action)
        {
            if (parent.ActionCount >= options.MaxActions || parent.Turn - _startTurnNumber >= options.MaxTurns
                || !CanSpend(policy.VerifyIncrementalSearch ? parent.ActionCount + 2 : 1)) return null;
            return ReplayOmissionStep(parent, action);
        }

        void Insert(SearchNode parent, int index, int? omit, int depth)
        {
            if (!CanSpend(1) || depth == 3) return;
            var sim = (CombatPredictionSimulator)parent.Snapshot.Simulator;
            var hand = sim.State.GetPlayerCombatState(_player).Hand.Cards;
            bool expanded = false;
            foreach (var card in EnumeratePlannedCardActions(new(parent, CardNameFirst: true)))
            {
                // Only add actions without a missing choice. Original choices
                // in the suffix still have to validate against their new hand.
                if (card.RequiresUnsupportedExistingChoice || card.RequiredEmptyChoice != null
                    || CardChoiceSupport.GetPotentialEffect(sim, hand[card.HandIndex]) != null) continue;
                if (!CanSpend(1) || !before(parent)) return;
                if (!expanded)
                {
                    _run.ReusedNodeSnapshots++;
                    _run.Expanded++;
                    expanded = true;
                }
                var child = Step(parent, card.Action);
                try
                {
                    if (child != null)
                    {
                        track.Trials++;
                        ReplaySuffix(child, index, omit);
                    }
                    after(parent);
                    if (child != null && !child.IsTerminal && child.Turn == parent.Turn)
                        Insert(child, index, omit, depth + 1);
                }
                finally { child?.Snapshot.ReleaseSimulator(); }
            }
        }

        void ReplaySuffix(SearchNode inserted, int index, int? omit)
        {
            var cursor = inserted;
            try
            {
                for (int i = index; i < actions.Count && !cursor.IsTerminal; i++)
                {
                    if (i == omit) continue;
                    if (cursor.Action?.Kind == PlanActionKind.EndTurn && actions[i].Kind != PlanActionKind.EndTurn
                        && cursor.Snapshot.DamageWindow.Pending >= cursor.Snapshot.EnemyHp)
                    {
                        // A changed draw may have invalidated the old suffix
                        // even though the next damage tick already wins.
                        var pass = Step(cursor, new(PlanActionKind.EndTurn, cursor.Turn));
                        if (pass != null)
                        {
                            try { Offer(pass); }
                            finally { pass.Snapshot.ReleaseSimulator(); }
                        }
                    }
                    var next = Step(cursor, actions[i]);
                    if (next == null) return;
                    if (!ReferenceEquals(cursor, inserted)) cursor.Snapshot.ReleaseSimulator();
                    cursor = next;
                }
                Offer(cursor);
            }
            finally { if (!ReferenceEquals(cursor, inserted)) cursor.Snapshot.ReleaseSimulator(); }
        }

        SimulationSnapshot ReplayStrict(SearchNode node)
        {
            var setup = _includeTurnSetup ? ReplayTurnSetup(node.GetTurnSetupChoices(), allowExecutionCapture: false) : null;
            try { return Replay(node.Actions, setup, _startTurnNumber, allowExecutionCapture: false, validateSelections: true); }
            finally { setup?.ReleaseSimulator(); }
        }

        void Offer(SearchNode candidate)
        {
            if (!EligibleLossWin(candidate)) return;
            var cost = LossWinCost(candidate);
            if (cost.CompareTo(best) >= 0 || !CanSpend(candidate.ActionCount)) return;
            var checkedState = ReplayStrict(candidate);
            try
            {
                AssertIncrementalEquivalent(candidate.Action!, candidate.Actions, candidate.Snapshot, checkedState);
                if (LossWinCost(candidate with { Snapshot = checkedState }) != cost)
                    throw new InvalidOperationException("Victory polish replay changed the terminal resource ledger.");
                if (stop()) return;
                best = cost;
                track.Improvements++;
                observe(candidate);
            }
            finally { checkedState.ReleaseSimulator(); }
        }
    }
}
