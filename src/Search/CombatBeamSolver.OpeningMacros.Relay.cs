namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private sealed partial class OpeningMacros
    {
        private readonly record struct BridgeLine(SearchNode Node, BridgeShape Shape, double Score);
        private readonly record struct BridgeShape(int Enemy, int Health, int Incoming,
            int Energy, int Hand, int Deck, int Drawn, int Setup, int Powers, int Potions);

        // A lethal preview before playing the next hand is not a forced phase
        // break. In a private setup pool the other lanes cannot try any of
        // these receipts. Carry alternatives across the threatened turn instead
        // of spending the whole slice enumerating permutations of one hand.
        private void RelayThreatenedOpening(Func<SearchNode, bool, List<SearchNode>?> expand, Func<bool> stop)
        {
            pool.ExpectNext(false);
            var work = solver._simulatedActionWork!;
            long initial = work.Total;
            int budget = solver._profile.SoftTimeBudgetMilliseconds;
            // Charge the whole opening against the lane clock. Leave at
            // least two fifths for the normal rollout, repairs and adoption.
            long deadline = Math.Min(3L * budget / 5, clock.ElapsedMilliseconds + 1400);
            int limit = 2 * Math.Min(3000, budget);
            bool conserve = options.Role == IlsRole.Conserve;
            int width = IlsOpeningPool.Capacity;
            var hand = new List<BridgeLine>(width);
            var next = new List<BridgeLine>(width);
            var settled = new List<BridgeLine>(width);
            int first = _starts[0].Node.Turn;
            bool Done() => stop() || solver._lossFirstBest != null || work.Total - initial >= limit ||
                clock.ElapsedMilliseconds >= deadline;
            try
            {
                foreach (var line in _starts)
                {
                    if (Done()) return;
                    var root = solver.RefreshReleasedFallback(line.Node);
                    hand.Add(new(root, Shape(root, 0), 0));
                    if (root.StateKey != line.Node.StateKey || !Ready(root, first))
                        throw new InvalidOperationException("Private tactical anchor changed during replay.");
                }
                for (int turn = first; hand.Count != 0 && turn < Math.Min(entry.Turn + options.MaxTurns,
                         first + 2 * IlsOpeningPool.LastTurn); turn++)
                {
                    for (int depth = 0; depth < 12 && hand.Count > 0; depth++)
                    {
                        foreach (var current in hand)
                        {
                            if (Done()) return;
                            var parent = current.Node;
                            if (parent.ActionCount >= options.MaxActions) continue;
                            bool spend = !conserve && depth == 0 && parent.PotionCount == 0 &&
                                parent.Snapshot.ProjectedPlayerHp < parent.Snapshot.PlayerHp;
                            if (expand(parent, spend) is not { } children) return;
                            foreach (var child in children)
                            {
                                if (child.IsTerminal || child.HasPredictionRisk ||
                                    child.BoundaryReason != SearchBoundaryReason.None ||
                                    child.Turn < turn || child.Turn > turn + 1)
                                {
                                    child.Snapshot.ReleaseSimulator();
                                    continue;
                                }
                                bool crossed = child.Turn != turn;
                                int powers = current.Shape.Powers + (child.Action is { Kind: PlanActionKind.PlayCard } card &&
                                    PowerCardIds.Value.Contains(card.CardId) ? 1 : 0);
                                Offer(crossed ? settled : next, child, powers, crossed);
                            }
                        }
                        Release(hand);
                        (next, hand) = (hand, next);
                    }
                    Release(hand);
                    (settled, hand) = (hand, settled);
                }
            }
            finally
            {
                _relayWork += work.Total - initial;
                Release(hand);
                Release(next);
                Release(settled);
                _starts.Clear();
            }

            static void Release(List<BridgeLine> lines)
            {
                foreach (var line in lines) line.Node.Snapshot.ReleaseSimulator();
                lines.Clear();
            }

            // Shape equality reserves space only inside this proposal beam.
            // Every continuation still follows its own cards, targets and RNG.
            static BridgeShape Shape(SearchNode node, int powers)
            {
                var s = node.Snapshot;
                return new(s.EnemyHp, s.PlayerHp, s.ProjectedPlayerHp, s.Energy, s.HandCount,
                    s.LiveDeckSize, s.TurnFlow.Drawn, IlsDamageWindow.SetupValue(s), powers, node.PotionCount);
            }

            void Offer(List<BridgeLine> lines, SearchNode node, int powers, bool crossed)
            {
                var s = node.Snapshot;
                var key = Shape(node, powers);
                double incoming = Math.Max(0, s.PlayerHp - s.ProjectedPlayerHp);
                double loss = s.CumulativePlayerHpLost + (crossed ? .1 : 1) * incoming;
                double race = Math.Max(0, s.EnemyHp - s.DamageWindow.Pending);
                double score = -race - 110 * s.AliveEnemyCount + 2 * OpeningLine.FocusGain(entry.Snapshot, s)
                    - (conserve ? 7 : 4) * loss + 7 * s.EnemyWeakTurns + 6 * s.EnemyVulnerableTurns
                    + (crossed ? 4 : 1) * s.HandCount + (crossed ? 7 : 2) * s.Energy
                    + 2 * s.ZeroCostPlayableCount + 3 * s.Stars + .35 * s.RetainedAttackValue
                    + (conserve ? 12 : 24) * powers + .25 * Math.Min(100, key.Setup) - node.PotionStrategicCost
                    + (crossed ? CombatValueGuidance.RankOpening(node) : s.ActionPrior);
                int same = -1, worst = 0;
                for (int i = 0; i < lines.Count; i++)
                {
                    if (key == lines[i].Shape) { same = i; break; }
                    if (lines[i].Score < lines[worst].Score) worst = i;
                }
                if (same < 0 && lines.Count < width)
                {
                    lines.Add(new(node, key, score));
                    return;
                }
                int slot = same < 0 ? worst : same;
                if (lines[slot].Score >= score) { node.Snapshot.ReleaseSimulator(); return; }
                lines[slot].Node.Snapshot.ReleaseSimulator();
                lines[slot] = new(node, key, score);
            }
        }
    }
}
