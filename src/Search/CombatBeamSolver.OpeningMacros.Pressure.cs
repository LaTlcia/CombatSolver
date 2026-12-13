using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private sealed partial class OpeningMacros
    {
        private int _pressureTurns;
        private long _pressureWork;

        private enum PressureBand { Safe, Hit, Lethal }
        private readonly record struct PressureShape(int Hp, int EnemyHp, int Potions, int Growth,
            int Vulnerable, int Deck, int Draw, int Conversion, PressureBand Band);
        private readonly record struct Position(SearchNode Node, PressureShape Shape, double Rank)
        {
            internal double Score(int slot)
            {
                int price = Node.PotionStrategicCost;
                double guard = Rank + 1.65 * Shape.Hp + 8 * Math.Min(3, Shape.Vulnerable);
                return slot switch
                {
                    0 => guard + Shape.Conversion - .3 * price,
                    1 => Rank - .36 * price,
                    2 => guard - .15 * price,
                    3 => guard - 3 * Shape.Deck - .04 * price,
                    4 => guard - Math.Abs(1 - Shape.Potions) * 8 - .2 * Shape.Deck,
                    5 => Rank - .72 * Shape.Hp - .55 * price,
                    _ => guard - 3 * Shape.Deck - .2 * price
                };
            }
        }

        // The shape is a diversity quota, never an equivalence key. Keep the
        // best distinct shapes for each objective as we stream the layer. No
        // branch simulator is retained by the lists, even across a wide choice.
        private sealed class PressureLayer(int width)
        {
            private readonly List<Position>?[] _lists = new List<Position>?[9];
            private readonly List<int> _order = [0, 1, 2, 3, 4, 5];
            private Position? _converter;
            internal readonly HashSet<StateFingerprint> Seen = [];
            internal int Count;

            internal void Add(Position position)
            {
                Count++;
                if (!Seen.Add(position.Node.StateKey)) return;
                if (position.Shape.Conversion > 0 && (_converter == null || position.Score(0) > _converter.Value.Score(0)))
                    _converter = position;
                int band = 6 + (int)position.Shape.Band;
                if (_lists[band] == null) _order.Insert(1, band);
                for (int i = 0; i <= 6; i++)
                {
                    int slot = i < 6 ? i : band;
                    var list = _lists[slot] ??= new(width);
                    double score = position.Score(slot);
                    int at = 0;
                    while (at < list.Count && list[at].Score(slot) >= score)
                    {
                        if (list[at].Shape == position.Shape) break;
                        at++;
                    }
                    if (at >= width || at < list.Count && list[at].Shape == position.Shape
                        && list[at].Score(slot) >= score) continue;
                    for (int j = at; j < list.Count; j++)
                        if (list[j].Shape == position.Shape) { list.RemoveAt(j); break; }
                    if (list.Count == width) list.RemoveAt(width - 1);
                    list.Insert(at, position);
                }
            }

            internal List<(Position Position, OpeningFamily Family)> Select()
            {
                var picks = new List<(Position, OpeningFamily)>(width);
                HashSet<PressureShape> selected = [];
                // Reserve one conversion and one representative per nonempty
                // pressure band before spending any spare seats on raw damage.
                if (_converter is { } conversion)
                {
                    picks.Add((conversion, OpeningFamily.Cycle));
                    selected.Add(conversion.Shape);
                }
                for (int depth = 0; depth < width; depth++)
                    foreach (int slot in _order)
                    {
                        if (slot == 0 && depth == 0 && _converter != null) continue;
                        if (_lists[slot] is not { } list || list.Count <= depth) continue;
                        var item = list[depth];
                        if (!selected.Add(item.Shape)) continue;
                        OpeningFamily family = slot switch
                        {
                            0 when item.Shape.Conversion > 0 => OpeningFamily.Cycle,
                            0 or 1 or 4 => OpeningFamily.Engine,
                            3 => OpeningFamily.Cycle,
                            5 or 8 => OpeningFamily.Tempo,
                            _ => OpeningFamily.Guard
                        };
                        picks.Add((item, family));
                        if (picks.Count == width) return picks;
                    }
                return picks;
            }
        }

        private Position MeasurePressure(SearchNode node, double conversion)
        {
            var s = node.Snapshot;
            var state = s.Simulator.State;
            var combat = (SimulatedCombatState)state.CombatState;
            int growth = 8 * combat.GetAmount<StrengthPower>(solver._player.Creature)
                + 4 * combat.GetAmount<DexterityPower>(solver._player.Creature);
            int vulnerable = 0, strength = 0;
            foreach (var enemy in combat.Enemies)
            {
                vulnerable = Math.Max(vulnerable, combat.GetAmount<VulnerablePower>(enemy));
                strength += combat.GetAmount<StrengthPower>(enemy);
            }
            var band = s.ProjectedPlayerHp >= s.PlayerHp ? PressureBand.Safe :
                s.ProjectedPlayerHp > 0 ? PressureBand.Hit : PressureBand.Lethal;
            var shape = new PressureShape(s.PlayerHp, s.EnemyHp, node.PotionCount, growth, vulnerable,
                s.LiveDeckSize, s.TurnFlow.DrawPile, (int)Math.Max(0, conversion), band);
            double value = 1.45 * s.PlayerHp - s.EnemyHp + 6 * Math.Min(3, vulnerable)
                + growth - 1.4 * strength + (band == PressureBand.Lethal ? 0 : 6);
            return new(node, shape, value);
        }

        private double Conversion(SearchNode parent, SearchNode child)
        {
            var (drawn, exhausted) = solver.IlsActionFlow(parent, child);
            if (exhausted == 0) return 0;
            if (child.Action is not { Kind: PlanActionKind.UsePotion, Choice: { Cards.Count: > 0 } choice })
                return drawn > 0 ? 12 : 0;
            // Use the actual draw, including effects that replace an exhausted
            // card with a new one without increasing hand size.
            if (drawn == 0 && child.Snapshot.HandCount <= parent.Snapshot.HandCount - choice.Cards.Count)
                return 0;
            double loss = 0;
            var hand = parent.Snapshot.Simulator.State.GetPlayerCombatState(solver._player).Hand.Cards;
            foreach (var token in choice.Cards)
            {
                int occurrence = token.SourceOccurrence;
                foreach (var card in hand)
                    if (CardChoiceSupport.MatchesToken(card, token) && occurrence-- == 0)
                    {
                        loss += CardChoiceSupport.DiscardLoss(card.Preview);
                        break;
                    }
            }
            return Math.Max(0, 30 - .5 * loss);
        }

        // One ordering of a hand per tactical situation in the fast probe.
        // Never reused by the exact cache, by another frontier or by replay.
        private StateFingerprint HandSample(SimulationSnapshot s)
        {
            StateFingerprintBuilder key = new();
            key.Add(s.PlayerHp);
            key.Add(s.PlayerBlock);
            key.Add(s.ProjectedPlayerHp);
            key.Add(s.Energy);
            key.Add(s.Stars);
            key.Add(s.EnemyHp);
            key.Add(s.EnemyBlock);
            key.Add(s.EnemyVulnerableTurns);
            key.Add(s.EnemyWeakTurns);
            key.Add(s.PersistentBuffValue);
            key.Add(s.RelicCounters.CounterValues);
            key.Add(s.TurnFlow.Drawn);
            key.Add(s.TurnFlow.Exhausted);
            key.Add(s.TurnFlow.DrawPile);
            key.Add(s.PotionUseCount);
            var hand = s.Simulator.State.GetPlayerCombatState(solver._player).Hand.Cards;
            foreach (var card in hand)
            {
                key.Add(card.Preview.Id.Entry);
                key.Add(card.Preview.CurrentUpgradeLevel);
            }
            return key.Finish();
        }

        // A single exploratory lane reserves optional selection potions for a
        // late conversion. Other lanes retain all early-drink and no-drink lines.
        // The receipt horizon is T5. Continue the narrow frontier beyond that
        // boundary to test whether the conversion actually survives the cycle.
        private void ProbePressure(Func<SearchNode, bool, List<SearchNode>?> expand, Func<bool> stop)
        {
            long initial = solver._simulatedActionWork!.Total;
            int time = solver._profile.SoftTimeBudgetMilliseconds;
            bool shortWindow = time <= 3_000;
            long deadline = Math.Min(time - Math.Min(100, time / 10), clock.ElapsedMilliseconds + 4_000);
            int width = shortWindow ? 4 : 6;
            long cap = (shortWindow ? 12_000 : 16_000) - _work;
            var front = _starts.ConvertAll(static l => l.Node);
            int firstTurn = front[0].Turn;
            bool Done() => stop() || clock.ElapsedMilliseconds >= deadline ||
                solver._simulatedActionWork.Total - initial >= cap;
            try
            {
                for (int turn = firstTurn; turn <= Math.Min(IlsOpeningPool.LastTurn + 5, options.MaxTurns) &&
                    front.Count != 0 && !Done(); turn++)
                {
                    long before = solver._simulatedActionWork.Total, start = clock.ElapsedMilliseconds;
                    var layer = new PressureLayer(width);
                    var samples = new HashSet<StateFingerprint>();
                    int parents = 0;
                    foreach (var old in front)
                    {
                        if (Done()) break;
                        samples.Clear();
                        var live = solver.RefreshReleasedFallback(old);
                        try
                        {
                            if (live.StateKey != old.StateKey) throw new InvalidOperationException("Pressure anchor changed.");
                            Visit(live, 0, false, 0);
                        }
                        finally { live.Snapshot.ReleaseSimulator(); }
                    }
                    _pressureTurns++;
                    if (solver._lossFirstBest != null || Done()) break;
                    front.Clear();
                    List<IlsOpeningPool.Seed> receipts = [];
                    int bands = 0;
                    foreach (var (position, family) in layer.Select())
                    {
                        var key = position.Node;
                        // The pool keeps the full sample. On a short clock
                        // forward two anchors plus any uncovered risk band.
                        int band = 1 << (int)position.Shape.Band;
                        bool advance = !shortWindow || front.Count < 2 || (bands & band) == 0;
                        bands |= band;
                        if (turn >= _horizon)
                        {
                            if (advance) front.Add(key);
                            continue;
                        }
                        if (Done()) break;
                        var live = solver.RefreshReleasedFallback(key);
                        if (advance) front.Add(live);
                        try
                        {
                            if (live.StateKey != key.StateKey || !Ready(live, turn + 1))
                                throw new InvalidOperationException("Pressure receipt changed.");
                            receipts.Add(new(family, IlsOpeningPool.Freeze(live.Actions), live.StateKey,
                                solver.CaptureDiagnosticContinuation(live.Snapshot), live.Snapshot.CumulativePlayerHpLost,
                                live.PotionCount, live.PotionStrategicCost) { Conversion = position.Shape.Conversion > 0 });
                        }
                        finally { if (!advance) live.Snapshot.ReleaseSimulator(); }
                    }
                    if (turn < _horizon)
                    {
                        pool.ExpectNext(receipts.Count > 0 && turn + 1 < _horizon);
                        pool.Publish(turn + 1, receipts.ToArray(), layer.Count, layer.Seen.Count,
                            parents, clock.ElapsedMilliseconds - start, solver._simulatedActionWork.Total - before);
                    }

                    void Visit(SearchNode parent, int depth, bool spent, double conversion)
                    {
                        if (parent.ActionCount >= options.MaxActions || Done()) return;
                        var s = parent.Snapshot;
                        if (depth > 1 && !samples.Add(HandSample(s))) return;
                        bool drink = !spent && s.Energy == 0 && s.HandCount > 0 && s.ProjectedPlayerHp < s.PlayerHp;
                        if (expand(parent, drink) is not { } children) return;
                        parents++;
                        try
                        {
                            foreach (var child in children)
                            {
                                if (Done()) break;
                                if (child.IsTerminal || child.HasPredictionRisk || child.BoundaryReason != SearchBoundaryReason.None)
                                    continue;
                                if (child.Turn == turn + 1 && Ready(child, turn + 1))
                                    layer.Add(MeasurePressure(child, conversion));
                                else if (child.Turn == turn && depth < 7)
                                {
                                    bool potion = child.Action!.Kind == PlanActionKind.UsePotion;
                                    if (potion && child.Action.Choice is not { Cards.Count: > 0 }) continue;
                                    Visit(child, depth + 1, spent || potion, conversion + Conversion(parent, child));
                                }
                            }
                        }
                        finally { ReleaseDroppedSnapshots(children, []); }
                    }
                }
            }
            finally
            {
                foreach (var anchor in front) anchor.Snapshot.ReleaseSimulator();
                _pressureWork = solver._simulatedActionWork.Total - initial;
                _work += _pressureWork;
                pool.ExpectNext(false);
                _starts.Clear();
            }
        }
    }
}
