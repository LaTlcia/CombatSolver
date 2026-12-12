using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private OpeningMacros? CreateOpeningMacros(SearchNode[] playableRoots, IlsOptions options, Stopwatch clock)
    {
        if (_startTurnNumber != 1 || _includeTurnSetup || _fixedPrefixActions.Count != 0 ||
            playableRoots is not [{ ActionCount: 0, HasPredictionRisk: false } seed] ||
            !options.LossFirst || options.MaxTurns < 2 || options.MaxActions < 3 ||
            _profile.MaxExpandedNodes < 48 || _profile.SoftTimeBudgetMilliseconds < 100)
            return null;
        var shared = policy.LocalLane?.OpeningPool;
        if (shared != null && options.Role == IlsRole.Primary) return null;
        return new(this, seed, options, clock, shared ?? new IlsOpeningPool(0), policy.LocalLane?.Index ?? 0);
    }

    // Produce once, resume the ordinary repair loop immediately after each
    // imported T2 start. The campaign belongs to this solver, not the pool.
    private sealed class OpeningMacros(CombatBeamSolver solver, SearchNode entry, IlsOptions options,
        Stopwatch clock, IlsOpeningPool pool, int index)
    {
        private int _visits, _verified;
        internal OpeningFamily? LastFamily { get; private set; }
        internal string Summary => $"{pool.Summary},verified={_verified}";

        internal List<SearchNode>? Take(Func<SearchNode, List<SearchNode>?> expand, Func<bool> stop)
        {
            LastFamily = null;
            int visit = _visits++;
            // Dedicated explorer starts immediately. A serial search first gets
            // all three ordinary repair styles and the protected potion probe.
            bool firstHelperVisit = visit == 0 && index != 0;
            if (!firstHelperVisit && (visit % 4 != 2 || index == 0 && visit < 6)) return null;
            if (pool.Begin(index)) Produce(expand, stop);
            if (stop()) return null;
            var preference = options.Role switch
            {
                IlsRole.Rescue => OpeningFamily.Guard,
                IlsRole.Conserve => OpeningFamily.Control,
                _ => (OpeningFamily)(_verified % 3),
            };
            if (pool.Take(preference, index) is not { } seed) return null;
            var path = Replay(seed, stop);
            if (path != null)
            {
                _verified++;
                LastFamily = seed.Family;
                options.OpeningObserver?.Invoke(options.Role, seed);
            }
            return path;
        }

        private void Produce(Func<SearchNode, List<SearchNode>?> expand, Func<bool> stop)
        {
            long start = clock.ElapsedMilliseconds;
            long deadline = start + (solver._profile.SoftTimeBudgetMilliseconds - start) / 6;
            int allowance = Math.Min(112, solver._profile.MaxExpandedNodes / 6);
            int depthLimit = Math.Min(16, options.MaxActions - 1);
            // With a short clock, reach the payoff of the early actions before
            // sampling more orders. Protect one line of each family at all widths.
            int width = Math.Clamp((int)((deadline - start) / 100), 3, 8);
            int expanded = 0, settled = 0;
            var openings = new List<OpeningLine>();
            var states = new HashSet<StateFingerprint>();
            List<OpeningLine> frontier = [new(entry)];
            var next = new List<OpeningLine>();
            var owned = new List<SearchNode>();
            var seeds = new List<IlsOpeningPool.Seed>(IlsOpeningPool.Capacity);
            try
            {
                // Only expand a T1 decision. Every legal EndTurn, including a
                // forced one, already owns the complete round simulation.
                for (int depth = 0; depth < depthLimit && frontier.Count != 0; depth++)
                {
                    // At most eight parents belong to frontier; do not release
                    // an unvisited one when compacting the next layer.
                    owned.Clear();
                    foreach (var opening in openings) owned.Add(opening.Node);
                    foreach (var line in frontier)
                    {
                        if (expanded >= allowance || clock.ElapsedMilliseconds >= deadline || stop()) break;
                        var children = expand(line.Node);
                        if (children == null) break;
                        expanded++;
                        owned.AddRange(children);
                        foreach (var child in children)
                        {
                            if (child.IsTerminal || child.HasPredictionRisk || child.BoundaryReason != SearchBoundaryReason.None)
                                continue;
                            bool crossed = child.Snapshot.Turn == entry.Turn + 1;
                            if (child.Turn != child.Snapshot.Turn) continue;
                            if (!crossed && (child.Turn != entry.Turn || depth + 1 >= depthLimit)) continue;
                            var candidate = line.Advance(solver, child, entry.Snapshot, crossed);
                            if (!crossed) { next.Add(candidate); continue; }
                            settled++;
                            // This is a sample, never a search/TT exclusion or a
                            // proof. Imported states still need strict replay.
                            if (states.Add(child.StateKey)) openings.Add(candidate);
                        }
                        // Cap simultaneous ownership even for a wide card-choice
                        // generator. An expansion batch is never retained in the pool.
                        if (owned.Count >= 96) Trim();
                    }
                    Trim();
                    foreach (var line in frontier) line.Node.Snapshot.ReleaseSimulator();
                    frontier = next;
                    next = [];
                    if (expanded >= allowance || clock.ElapsedMilliseconds >= deadline || stop()) break;
                }
                // Only the winners pay for a full continuation stamp. Intermediate
                // T2 starts stay bounded and lane-local until they are displaced.
                foreach (var opening in openings)
                {
                    if (stop()) break;
                    var node = solver.RefreshReleasedFallback(opening.Node);
                    try
                    {
                        if (node.StateKey != opening.Node.StateKey || !Ready(node))
                            throw new InvalidOperationException("开局宏搜索未抵达可操作的下一回合。");
                        seeds.Add(new(opening.Family, IlsOpeningPool.Freeze(node.Actions), node.StateKey,
                            solver.CaptureDiagnosticContinuation(node.Snapshot), node.Snapshot.CumulativePlayerHpLost,
                            node.PotionCount, node.PotionStrategicCost));
                    }
                    finally { node.Snapshot.ReleaseSimulator(); }
                }
            }
            finally
            {
                ReleaseDroppedSnapshots(owned, []);
                foreach (var line in frontier) line.Node.Snapshot.ReleaseSimulator();
            }
            pool.Publish(seeds.ToArray(), settled, states.Count, expanded, clock.ElapsedMilliseconds - start);

            void Trim()
            {
                next = SelectOpeningLines(next, width);
                openings = SelectOpeningLines(openings, IlsOpeningPool.Capacity);
                var keep = new List<SearchNode>(next.Count + openings.Count);
                foreach (var item in next) keep.Add(item.Node);
                foreach (var item in openings) keep.Add(item.Node);
                ReleaseDroppedSnapshots(owned, keep);
                owned = keep;
            }
        }

        private bool Ready(SearchNode node)
        {
            var sim = node.Snapshot.Simulator;
            return node.Turn == entry.Turn + 1 && node.Snapshot.Turn == node.Turn &&
                !node.IsTerminal && !node.HasPredictionRisk && node.BoundaryReason == SearchBoundaryReason.None &&
                sim.IsInProgress && sim.State.CombatState is SimulatedCombatState
                    { CurrentSide: CombatSide.Player, HasPendingChoice: false } &&
                sim.State.GetPlayerCombatState(solver._player).Phase == PlayerTurnPhase.Play;
        }

        // Even the producer restores a fresh, local receipt for every action.
        // Importing the sender's nodes would alias released prefix snapshots.
        private List<SearchNode>? Replay(IlsOpeningPool.Seed seed, Func<bool> stop)
        {
            var node = solver.RefreshReleasedFallback(entry);
            List<SearchNode> path = [entry];
            bool transferred = false;
            try
            {
                foreach (var action in seed.Actions)
                {
                    if (stop()) return null;
                    var next = solver.ReplayOmissionStep(node, action)
                        ?? throw new InvalidOperationException($"开局宏步重放失败，动作 {path.Count} / {action.ActionTitle}。");
                    node.Snapshot.ReleaseSimulator();
                    node = next;
                    path.Add(node);
                }
                if (!Ready(node) || node.StateKey != seed.State || node.PotionCount != seed.Potions ||
                    node.PotionStrategicCost != seed.Price || node.Snapshot.CumulativePlayerHpLost != seed.HpLost ||
                    solver.CaptureDiagnosticContinuation(node.Snapshot) != seed.Stamp)
                    throw new InvalidOperationException("开局宏步重放的第二回合状态或资源账本与原分支不一致。");
                transferred = true;
                return path;
            }
            finally { if (!transferred) node.Snapshot.ReleaseSimulator(); }
        }
    }
}
