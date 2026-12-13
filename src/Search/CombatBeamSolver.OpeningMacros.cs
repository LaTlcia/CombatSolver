using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private OpeningMacros? CreateOpeningMacros(SearchNode[] playableRoots, IlsOptions options, Stopwatch clock)
    {
        if (_startTurnNumber != 1 || _includeTurnSetup && _focusedSetup == null || _fixedPrefixActions.Count != 0 ||
            playableRoots is not [{ ActionCount: 0, HasPredictionRisk: false } seed] ||
            !options.LossFirst || options.MaxTurns < 2 || options.MaxActions < 3 ||
            options.TacticalSeed == null && (_profile.MaxExpandedNodes < 48 || _profile.SoftTimeBudgetMilliseconds < 100))
            return null;
        // Only Play roots can exchange bare action prefixes. Two setup choices
        // can have identical action labels and completely different decks and RNG.
        var shared = _includeTurnSetup ? null : policy.LocalLane?.OpeningPool;
        if (shared != null && options.Role == IlsRole.Primary) return null;
        var pool = shared ?? new IlsOpeningPool(policy.LocalLane?.Index ?? 0, privateSetup: _includeTurnSetup);
        // Workers receive a receipt, not the producer's live pressure flag.
        if (options.TacticalPreference.HasValue && seed.Snapshot.HasSimulator &&
            OpeningTactics.RequiresPressureProbe(seed.Snapshot)) pool.MarkPressure();
        return new(this, seed, options, clock, pool, policy.LocalLane?.Index ?? 0);
    }

    // Publish one settled layer at a time. The producer owns released local
    // paths; the pool owns only receipts.
    private sealed partial class OpeningMacros(CombatBeamSolver solver, SearchNode entry, IlsOptions options,
        Stopwatch clock, IlsOpeningPool pool, int index)
    {
        private int _visits, _verified, _expanded, _nextTurn = 2, _horizon = 2;
        private long _work, _elapsed, _relayWork;
        private OpeningTactics _tactics;
        private SearchNode? _imported;
        private List<OpeningLine> _starts = [];
        internal OpeningFamily? LastFamily { get; private set; }
        internal string Summary => $"{pool.Summary},verified={_verified},relay_work={_relayWork},pressure={_pressureTurns},pressure_work={_pressureWork}";
        internal IlsOpeningPool Pool => pool;
        internal long ProductionWork => _work;
        private bool ShortPipeline => index != 0 && _tactics.Extended &&
            solver._profile.SoftTimeBudgetMilliseconds <= 3000;
        internal bool ProtectShortRollouts => (index != 0 || options.TacticalPreference.HasValue) &&
            solver._profile.SoftTimeBudgetMilliseconds < 2500 && !pool.Pressure;
        private bool LethalFrontier => _nextTurn > 2 && _starts.Count != 0 &&
            _starts.TrueForAll(static l => l.Node.Snapshot.ProjectedPlayerHp <= 0);

        internal List<SearchNode>? Take(Func<SearchNode, List<SearchNode>?> expand, Func<bool> stop,
            Func<SearchNode, bool, List<SearchNode>?>? pressureExpand = null)
        {
            LastFamily = null;
            int visit = _visits++;
            if (visit == 0 && options.TacticalSeed is { } external)
                return Import(external, stop, external: true);
            if (options.TacticalSeed != null && ProtectShortRollouts) return null;

            bool firstHelperVisit = visit == 0 && index != 0;
            if (!firstHelperVisit && (visit % 4 != 2 || index == 0 && visit < 6)) return null;
            if (pool.Begin(index))
            {
                var live = solver.RefreshReleasedFallback(entry);
                try { _tactics = OpeningTactics.Capture(solver, live.Snapshot); }
                finally { if (!ReferenceEquals(live, entry)) live.Snapshot.ReleaseSimulator(); }
                _starts = [new(entry, Asleep: _tactics.Asleep)];
                _horizon = Math.Min(options.MaxTurns, _tactics.Extended ? IlsOpeningPool.LastTurn : 3);
                pool.SetHorizon(_horizon);
                if (AdvanceLayer()) return null;
                // On a tight ordinary clock yield after T2. Later layers
                // can still be built between walks. Never delay a lethal pivot.
                while (_nextTurn <= _horizon && _starts.Count != 0 &&
                    (ProtectShortRollouts ? pressureExpand != null && LethalFrontier : ShortPipeline) && !stop())
                    if (AdvanceLayer()) return null;
            }
            else if (index == pool.Producer && _nextTurn <= _horizon && _starts.Count != 0 &&
                visit >= (_tactics.Extended || entry.Snapshot.AliveEnemyCount > 1 ? 2 : 10))
            {
                if (AdvanceLayer()) return null;
            }
            if (stop()) return null;
            // A survival incumbent gets one independent repair cycle before
            // taking a later layer. Deep engine handoffs still enter immediately.
            int latest = (!pool.Extended || solver._profile.SoftTimeBudgetMilliseconds <= 3000) &&
                options.Role == IlsRole.Rescue &&
                options.TacticalPreference == null && _visits < options.StallLimit * 2
                ? 2 : IlsOpeningPool.LastTurn;
            var preference = options.TacticalPreference ?? (options.Role switch
            {
                IlsRole.Rescue => OpeningFamily.Guard,
                IlsRole.Conserve when !pool.Extended => OpeningFamily.Guard,
                IlsRole.Conserve => OpeningFamily.Tempo,
                _ => (OpeningFamily)(_verified % 4),
            });
            return pool.Take(preference, index, latest) is { } seed ? Import(seed, stop, external: false) : null;

            bool AdvanceLayer()
            {
                // A wind-up can first expose a lethal attack after turn one.
                // Keep the receipts already sent and switch at the next boundary.
                if (pressureExpand != null && (_tactics.Pressure || LethalFrontier))
                {
                    _horizon = Math.Min(options.MaxTurns, IlsOpeningPool.LastTurn);
                    pool.SetHorizon(_horizon);
                    _nextTurn = _horizon + 1;
                    // A projected threat on a fresh hand does not disable the
                    // later paid-win repair track for this private opening.
                    if (pool.PrivateSetup && !_tactics.Pressure)
                        RelayThreatenedOpening(pressureExpand, stop);
                    else
                    {
                        pool.MarkPressure();
                        ProbePressure(pressureExpand, stop);
                    }
                    return true;
                }
                ProduceLayer(expand, stop, pressureExpand);
                return false;
            }
        }

        private readonly record struct RelayShape(int EnemyHp, int Hp, int Block, int Pending,
            int Hand, int Energy, int Shuffles);

        // The conserving worker gets one second look at its verified prefix,
        // after the ordinary resource walk has finished and released the node.
        internal void RelayImported(Func<SearchNode, List<SearchNode>?> expand, Func<bool> stop)
        {
            if (_imported is not { } start) return;
            _imported = null;
            if (!ProtectShortRollouts || stop()) return;
            long now = clock.ElapsedMilliseconds;
            long remaining = solver._profile.SoftTimeBudgetMilliseconds - now;
            if (remaining < 250) return;
            long deadline = now + Math.Min(250, remaining / 5);
            RunRelay(start, expand, () => stop() || clock.ElapsedMilliseconds >= deadline,
                focus: start.Snapshot.AliveEnemyCount > 1, width: 2, limit: (int)remaining / 2, imported: true);
        }

        // Once a long setup has actually settled, use a small, bounded
        // rollout to bridge the next reshuffle. The ordinary expansion callback
        // observes every terminal sibling and owns all time/node accounting.
        // No sampled position or approximate rank is evidence for pruning.
        internal void Relay(SearchNode start, Func<SearchNode, List<SearchNode>?> expand, Func<bool> stop)
        {
            if (index == 0 || ProtectShortRollouts || _pressureTurns > 0 || _relayWork != 0 ||
                start.HasPredictionRisk || stop()) return;
            int budget = solver._profile.SoftTimeBudgetMilliseconds;
            // A short request may run out of opening time before the last
            // draw. Bridge from a settled earlier layer with a narrower rollout.
            bool early = pool.Extended && budget <= 3000;
            bool focus = !pool.Extended && entry.Snapshot.AliveEnemyCount > 1 && options.Role == IlsRole.Explore;
            int bridgeFrom = early && index == pool.Producer ? 4 : early || focus ? 3 : IlsOpeningPool.LastTurn;
            if (start.Turn < bridgeFrom ||
                !focus && start.PotionCount != 0) return;
            int limit = Math.Clamp(budget / 2, early ? 600 : 1800, 3500);
            int width = early ? 3 : focus ? 5 : 7;
            RunRelay(start, expand, stop, focus, width, limit, imported: false);
        }

        private void RunRelay(SearchNode start, Func<SearchNode, List<SearchNode>?> expand, Func<bool> stop,
            bool focus, int width, int limit, bool imported)
        {
            long before = solver._simulatedActionWork!.Total;
            int endTurn = Math.Min(IlsOpeningPool.LastTurn + 5, entry.Turn + options.MaxTurns);
            var origin = imported ? solver.RefreshReleasedFallback(start) : start;
            List<SearchNode> active = [origin], next = [], settled = [];
            try
            {
                if (imported && (origin.StateKey != start.StateKey || !Ready(origin, start.Turn)))
                    throw new InvalidOperationException("Tactical relay changed the verified prefix.");
                for (int turn = start.Turn; turn < endTurn && active.Count > 0; turn++)
                {
                    for (int depth = 0; depth < 12 && active.Count > 0; depth++)
                    {
                        foreach (var parent in active)
                        {
                            if (stop() || solver._simulatedActionWork.Total - before >= limit) return;
                            if (parent.ActionCount >= options.MaxActions) continue;
                            if (expand(parent) is not { } children) return;
                            foreach (var child in children)
                            {
                                // The imported callback already omits optional uses;
                                // required potions can still have a playable suffix.
                                if (child.IsTerminal || child.HasPredictionRisk ||
                                    !imported && child.PotionCount != start.PotionCount ||
                                    child.BoundaryReason != SearchBoundaryReason.None)
                                    child.Snapshot.ReleaseSimulator();
                                else if (child.Turn == turn) next.Add(child);
                                else if (child.Turn == turn + 1) settled.Add(child);
                                else child.Snapshot.ReleaseSimulator();
                            }
                        }
                        Release(active);
                        Select(next, false);
                        Select(settled, true);
                        (active, next) = (next, active);
                    }
                    Release(active);
                    (active, settled) = (settled, active);
                }
            }
            finally
            {
                _relayWork = solver._simulatedActionWork.Total - before;
                Release(active);
                Release(next);
                Release(settled);
            }

            static void Release(List<SearchNode> nodes)
            {
                foreach (var node in nodes) node.Snapshot.ReleaseSimulator();
                nodes.Clear();
            }

            void Select(List<SearchNode> nodes, bool crossed)
            {
                if (nodes.Count <= width) return;
                Span<RelayShape> shapes = stackalloc RelayShape[width];
                for (int slot = 0; slot < width; slot++)
                {
                    int best = slot;
                    RelayShape shape = default;
                    double max = double.NegativeInfinity;
                    bool race = (slot + index) % 3 == 0;
                    for (int i = slot; i < nodes.Count; i++)
                    {
                        var s = nodes[i].Snapshot;
                        int remaining = Math.Max(0, s.EnemyHp - s.DamageWindow.Pending);
                        int incoming = Math.Max(0, s.PlayerHp - s.ProjectedPlayerHp);
                        var key = new RelayShape(s.EnemyHp, s.PlayerHp, s.PlayerBlock,
                            s.DamageWindow.Pending, s.HandCount, s.Energy, s.ShufflesCrossed);
                        double risk = s.CumulativePlayerHpLost + (crossed ? .18 : 1) * incoming;
                        double score = -remaining - (race ? 1.2 : 4.8) * risk
                            + (crossed ? 4 : 1.5) * s.HandCount + (crossed ? 6 : 2) * s.Energy
                            + 2 * s.ZeroCostPlayableCount + .25 * s.ReachableHandValue
                            + .5 * IlsDamageWindow.SetupValue(s) + (shapes[..slot].Contains(key) ? 0 : 18);
                        if (focus)
                            score += 65 * (start.Snapshot.AliveEnemyCount - s.AliveEnemyCount)
                                + 6 * s.EnemyVulnerableTurns + 4 * s.EnemyWeakTurns
                                + .45 * s.RetainedAttackValue + .3 * s.FutureResourceValue
                                + 3 * s.Stars + 4 * s.Energy - 2.5 * risk;
                        if (score > max) (max, best, shape) = (score, i, key);
                    }
                    shapes[slot] = shape;
                    (nodes[slot], nodes[best]) = (nodes[best], nodes[slot]);
                }
                for (int i = width; i < nodes.Count; i++) nodes[i].Snapshot.ReleaseSimulator();
                nodes.RemoveRange(width, nodes.Count - width);
            }
        }

        private void ProduceLayer(Func<SearchNode, List<SearchNode>?> expand, Func<bool> stop,
            Func<SearchNode, bool, List<SearchNode>?>? pressureExpand)
        {
            int turn = _nextTurn++;
            long start = clock.ElapsedMilliseconds;
            long totalMs = solver._profile.SoftTimeBudgetMilliseconds;
            long available = totalMs / 4 - _elapsed;
            // Publish a three-seat T2 frontier before the first short walk.
            // Extended setups get half of the opening allowance up front;
            // later layers divide only what remains of the same quarter.
            bool protectedOpening = turn == 2 && ProtectShortRollouts && !_tactics.Pressure;
            if (!protectedOpening && (ShortPipeline || _tactics.Extended && ProtectShortRollouts))
                available /= _horizon - turn + 1;
            long layerMs = protectedOpening ? totalMs / (_tactics.Extended ? 8 : 6) : (totalMs - start) / 6;
            long deadline = start + Math.Min(layerMs, available);
            int allowance = Math.Min(112, solver._profile.MaxExpandedNodes / 6 - _expanded);
            int depthLimit = Math.Min(_tactics.Extended ? 24 : 16, options.MaxActions - 1);
            var work = solver._simulatedActionWork!;
            long initial = work.Total;
            long capacity = Math.Clamp(2 * totalMs, 6_000, 16_000);
            long slice = (capacity - _work) / (_horizon - turn + 1);
            if (deadline <= start || allowance <= 0 || slice <= 0)
            {
                _starts.Clear();
                pool.ExpectNext(false);
                return;
            }
            // An expansion is atomic. Stop before the next parent, and debit
            // any overshoot from remaining layers rather than admitting a second slice.
            bool Exhausted() => work.Total - initial >= slice || clock.ElapsedMilliseconds >= deadline || stop();
            // Keep the first frontier narrow without throwing away the
            // payload, redraw and delayed-damage signals used to rank it.
            bool shortOpening = turn == 2 && ShortPipeline;
            var tactics = shortOpening && (_tactics.Pressure || pool.Pressure)
                ? _tactics with { Extended = false } : _tactics;
            int representatives = ShortPipeline && turn > 2 ? 6 : IlsOpeningPool.Capacity;
            int width = protectedOpening ? 3
                : turn == 2 && (!tactics.Extended || shortOpening) ? Math.Clamp((int)((deadline - start) / 100), 3, 8)
                : Math.Clamp((int)(slice / 200), 6, representatives);
            bool conserveGuard = protectedOpening && !_tactics.Extended && index != 0 &&
                options.Role == IlsRole.Explore && options.TacticalPreference == null;
            int expanded = 0, settled = 0;
            bool advanced = false;
            // All scratch here belongs to this layer. Alternate the candidate
            // and leader lists so pruning a depth never strands a live handle.
            var openings = new List<OpeningLine>(32);
            var spare = new List<OpeningLine>(32);
            var keep = new List<SearchNode>(32);
            var states = new HashSet<StateFingerprint>();
            var frontier = _starts;
            _starts = [];
            var next = new List<OpeningLine>(48);
            var owned = new List<SearchNode>(96);
            var seeds = new List<IlsOpeningPool.Seed>(IlsOpeningPool.Capacity);
            try
            {
                for (int depth = 0; depth < depthLimit && frontier.Count != 0; depth++)
                {
                    owned.Clear();
                    foreach (var opening in openings) owned.Add(opening.Node);
                    foreach (var line in frontier)
                    {
                        if (expanded >= allowance || Exhausted()) break;
                        if (line.Node.ActionCount >= options.MaxActions - 1) continue;
                        var live = solver.RefreshReleasedFallback(line.Node);
                        List<SearchNode>? children;
                        try
                        {
                            if (live.StateKey != line.Node.StateKey) throw new InvalidOperationException("Tactical prefix changed.");
                            children = conserveGuard && depth > 0 && line.Family == OpeningFamily.Guard &&
                                pressureExpand != null ? pressureExpand(live, false) : expand(live);
                        }
                        finally { live.Snapshot.ReleaseSimulator(); }
                        if (children == null) break;
                        expanded++;
                        advanced |= depth != 0;
                        owned.AddRange(children);
                        foreach (var child in children)
                        {
                            if (child.IsTerminal || child.HasPredictionRisk || child.BoundaryReason != SearchBoundaryReason.None)
                                continue;
                            bool crossed = child.Snapshot.Turn == turn;
                            if (child.Turn != child.Snapshot.Turn) continue;
                            if (!crossed && (child.Turn != turn - 1 || depth + 1 >= depthLimit)) continue;
                            var candidate = line.Advance(solver, child, entry.Snapshot, crossed, tactics);
                            if (!crossed) { next.Add(candidate); continue; }
                            settled++;
                            // Sampling only. Importing a candidate always requires strict replay.
                            if (states.Add(child.StateKey)) openings.Add(candidate);
                        }
                        if (owned.Count >= 96) Trim();
                    }
                    Trim();
                    foreach (var line in frontier) line.Node.Snapshot.ReleaseSimulator();
                    frontier.Clear();
                    (frontier, next) = (next, frontier);
                    if (expanded >= allowance || Exhausted()) break;
                }
                // When a slice expires during the first batch, these are
                // mostly bare passes from the previous turn. Keep taking
                // quality seeds from the last completed layer instead.
                if (turn > 2 && !advanced && Exhausted())
                    openings.Clear();
                foreach (var opening in openings)
                {
                    if (stop()) break;
                    var node = solver.RefreshReleasedFallback(opening.Node);
                    try
                    {
                        if (node.StateKey != opening.Node.StateKey || !Ready(node, turn))
                            throw new InvalidOperationException("战术宏搜索未抵达可操作的下一回合。");
                        seeds.Add(new(opening.Family, IlsOpeningPool.Freeze(node.Actions), node.StateKey,
                            solver.CaptureDiagnosticContinuation(node.Snapshot), node.Snapshot.CumulativePlayerHpLost,
                            node.PotionCount, node.PotionStrategicCost));
                        if (turn < _horizon)
                            _starts.Add(opening with { Woke = false, Origin = node.StateKey.First,
                                FirstMove = 0, PayloadFirst = false });
                    }
                    finally { node.Snapshot.ReleaseSimulator(); }
                }
            }
            finally
            {
                ReleaseDroppedSnapshots(owned, []);
                foreach (var line in frontier) line.Node.Snapshot.ReleaseSimulator();
            }
            long used = work.Total - initial;
            long elapsed = clock.ElapsedMilliseconds - start;
            _work += used;
            _elapsed += elapsed;
            _expanded += expanded;
            pool.ExpectNext(_starts.Count != 0 && turn < Math.Min(_horizon, 4)
                && _work < capacity && _elapsed < totalMs / 4);
            pool.Publish(turn, seeds.ToArray(), settled, states.Count, expanded, elapsed, used);

            void Trim()
            {
                SelectOpeningLines(next, width, tactics.Extended, spare);
                (next, spare) = (spare, next);
                SelectOpeningLines(openings, representatives, tactics.Extended, spare);
                (openings, spare) = (spare, openings);
                keep.Clear();
                foreach (var item in next) keep.Add(item.Node);
                foreach (var item in openings) keep.Add(item.Node);
                ReleaseDroppedSnapshots(owned, keep);
                (owned, keep) = (keep, owned);
            }
        }

        private bool Ready(SearchNode node, int turn)
        {
            var sim = node.Snapshot.Simulator;
            return node.Turn == turn && node.Snapshot.Turn == turn &&
                !node.IsTerminal && !node.HasPredictionRisk && node.BoundaryReason == SearchBoundaryReason.None &&
                sim.IsInProgress && sim.State.CombatState is SimulatedCombatState
                    { CurrentSide: CombatSide.Player, HasPendingChoice: false } &&
                sim.State.GetPlayerCombatState(solver._player).Phase == PlayerTurnPhase.Play;
        }

        // Even the producer restores a fresh, local receipt for every action.
        // Importing the sender's nodes would alias released prefix snapshots.
        private List<SearchNode>? Import(IlsOpeningPool.Seed seed, Func<bool> stop, bool external)
        {
            Exception Mismatch(string reason) => external ? new InvalidDataException("Tactical seed: " + reason)
                : new InvalidOperationException("Tactical seed: " + reason);
            if (seed.Actions.IsDefaultOrEmpty || seed.Actions.Length >= options.MaxActions)
                throw Mismatch("invalid action count");
            var end = seed.Actions[^1];
            int turn = end.Turn + 1;
            if (turn < 2 || turn > (external ? 4 : IlsOpeningPool.LastTurn) || turn > options.MaxTurns ||
                end.Kind != PlanActionKind.EndTurn && !end.EndsPlayerTurn)
                throw Mismatch("not an actionable turn boundary");
            var node = solver.RefreshReleasedFallback(entry);
            List<SearchNode> path = [entry];
            bool transferred = false;
            try
            {
                foreach (var action in seed.Actions)
                {
                    if (stop()) return null;
                    var next = solver.ReplayOmissionStep(node, action)
                        ?? throw Mismatch($"action {path.Count} at T{action.Turn}");
                    node.Snapshot.ReleaseSimulator();
                    node = next;
                    path.Add(node);
                }
                if (!Ready(node, turn)) throw Mismatch($"invalid T{turn} decision");
                if (node.StateKey != seed.State) throw Mismatch($"T{turn} state {node.StateKey} expected {seed.State}");
                if (node.PotionCount != seed.Potions || node.PotionStrategicCost != seed.Price ||
                    node.Snapshot.CumulativePlayerHpLost != seed.HpLost)
                    throw Mismatch($"T{turn} resource ledger");
                var stamp = solver.CaptureDiagnosticContinuation(node.Snapshot);
                if (stamp != seed.Stamp) throw Mismatch($"T{turn} " + seed.Stamp.DescribeFirstDifference(stamp));
                _verified++;
                LastFamily = seed.Family;
                options.OpeningObserver?.Invoke(options.Role, seed);
                if (external && index == 0 && options.Role == IlsRole.Conserve &&
                    options.TacticalPreference == OpeningFamily.Cycle && ProtectShortRollouts &&
                    !OpeningTactics.RequiresPressureProbe(node.Snapshot))
                    _imported = node;
                transferred = true;
                return path;
            }
            finally { if (!transferred) node.Snapshot.ReleaseSimulator(); }
        }
    }
}
