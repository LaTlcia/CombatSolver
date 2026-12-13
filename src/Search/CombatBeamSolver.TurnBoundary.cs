namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // The two caches have different keys and lifetimes. A checkpoint belongs to one
    // exact prefix. A transposition can only lend its immediate, fully evaluated
    // successors; it never lends the prefix, combat history or the next simulator.
    private sealed class IlsTurnCache(bool transpositions, bool checkpoints)
    {
        // At most one frozen simulator per entry, never a graph per successor.
        // First occurrences occupy two probation slots; a repeat upgrades the
        // parent even if its initial expansion has already fallen out of the LRU.
        public const int MaxCheckpoints = 16, MaxTurnGraphs = 16;
        private readonly Lru<SimulationSnapshot, SimulationSnapshot.Frozen> cuts = new(MaxCheckpoints);
        private readonly Lru<(StateFingerprint, bool), Expansion> turns = new(MaxTurnGraphs - 2);
        private readonly Lru<(StateFingerprint, bool), Expansion> probation = new(2);
        private readonly ushort[] seen = new ushort[2048];
        private sealed record Expansion(SimulationSnapshot Key, SimulationSnapshot.Frozen Origin,
            IReadOnlyList<PlanAction> Actions, bool HasNonPotionAction, int FutureSoldHp, int PotionCount,
            int PotionStrategicCost, PowerCommitment? Commitment, Edge[] Edges);
        private readonly record struct Edge(PlanAction Action, SimulationSnapshot Score, CachedTurnProjection Projection);

        public int Lookups, Hits, SameNode, Permutations, Rejections, ContextMiss, LedgerMiss, Restores, Skipped, Replayed;
        private string _lastMiss = "none";
        public int PeakGraphs => cuts.Peak + turns.Peak + probation.Peak;
        public string Summary =>
            $"turn_boundary_tt_lookups={Lookups} turn_boundary_tt_hits={Hits} tt_same_node={SameNode} " +
            $"tt_permutations={Permutations} tt_rejected={Rejections} tt_context={ContextMiss} tt_ledger={LedgerMiss} tt_last_miss={_lastMiss} " +
            $"checkpoint_hits={Restores} checkpoint_saved_actions={Skipped} " +
            $"checkpoint_suffix_actions={Replayed} cache_peak_slots={PeakGraphs}";

        public bool CanCompare(SearchNode node) => transpositions && AtTurnStart(node) && Eligible(node.Snapshot);

        private static bool AtTurnStart(SearchNode node)
            => node.Parent is { } parent && node.Turn == node.Snapshot.Turn && node.Turn > parent.Turn;

        private static bool Eligible(SimulationSnapshot s)
            => !s.HasRisk && s.BoundaryReason == SearchBoundaryReason.None
                && s.LiveDeckSize <= 160 && s.HistoryEntryCount <= 2048 && s.HasSimulator
                && !s.Simulator.IsRecordingActionRelicTriggers;

        public void RememberCut(SearchNode key, SearchNode live)
        {
            // Replay identifies a hot cut. Never store a continuation by a state
            // hash: two equal hands can have completely different opening choices.
            if (!checkpoints || live.ActionCount == 0 || !Eligible(live.Snapshot)
                || !AtTurnStart(live) && ReferenceEquals(key, live)) return;
            var frozen = new SimulationSnapshot.Frozen(live.Snapshot);
            cuts.Put(key.Snapshot, frozen);
            if (!ReferenceEquals(key, live)) cuts.Put(live.Snapshot, frozen);
        }

        public SimulationSnapshot? Restore(CombatBeamSolver solver, SearchNode target)
        {
            if (!checkpoints || target.ActionCount == 0) return null;
            for (SearchNode? point = target; point?.Parent != null; point = point.Parent)
            {
                if (!cuts.Find(point.Snapshot, out var frozen)) continue;
                int count = target.ActionCount - point.ActionCount;
                PlanAction[] suffix = count == 0 ? [] : new PlanAction[count];
                SearchNode cursor = target;
                for (int i = count - 1; i >= 0; --i, cursor = cursor.Parent!)
                    suffix[i] = cursor.Action ?? throw new InvalidOperationException("Missing ILS checkpoint action.");
                if (!ReferenceEquals(cursor, point))
                    throw new InvalidOperationException("Broken ILS checkpoint prefix.");
                // An exact checkpoint already contains all evaluated fields.
                // Give the caller an isolated simulator without another Snapshot.
                SimulationSnapshot snapshot;
                if (count == 0)
                {
                    solver._run.WorkPacer.YieldIfNeeded();
                    solver._run.ForkCount++;
                    var measurement = solver._run.Performance.Begin();
                    try { snapshot = frozen.Fork(); }
                    finally { solver._run.Performance.End(SearchMetricPhase.Fork, measurement); }
                }
                else snapshot = solver.Replay(suffix, frozen.Open(), point.Turn, point.ActionCount,
                    allowExecutionCapture: false);
                if (snapshot.StateKey != target.StateKey || snapshot.Turn != target.Snapshot.Turn
                    || snapshot.BoundaryReason != target.Snapshot.BoundaryReason)
                {
                    snapshot.ReleaseSimulator();
                    throw new InvalidOperationException("ILS checkpoint changed the restored position.");
                }
                Restores++;
                Skipped += point.ActionCount;
                Replayed += count;
                return snapshot;
            }
            return null;
        }

        public void RememberExpansion(SearchNode key, SearchNode live, bool potions, List<SearchNode> children)
        {
            if (children.Count is 0 or > 24) return;
            foreach (var child in children)
                if (!Eligible(child.Snapshot)) return;

            // Store the caller's release handles, not copies of the simulators.
            // The caller scores and releases these before the next lookup. A
            // still-live handle can never be borrowed by another prefix.
            var edges = new Edge[children.Count];
            for (int i = 0; i < edges.Length; ++i)
            {
                var child = children[i];
                edges[i] = new(child.Action!, child.Snapshot, new(child.PowerCommitment));
            }
            var expansion = new Expansion(key.Snapshot, new(live.Snapshot),
                key.Actions, live.HasNonPotionAction, live.FutureSoldHp, live.PotionCount, live.PotionStrategicCost,
                live.PowerCommitment, edges);
            // A collision in this frequency hint only affects eviction priority.
            ref ushort tag = ref seen[(int)(live.StateKey.First & (ulong)(seen.Length - 1))];
            ushort signature = (ushort)(live.StateKey.Second | 1);
            var store = tag == signature ? turns : probation;
            tag = signature;
            store.Put((live.StateKey, potions), expansion);
        }

        public List<SearchNode>? Reuse(CombatBeamSolver solver, SearchNode key, SearchNode live, bool potions)
        {
            Lookups++;
            var bucket = (live.StateKey, potions);
            if (!turns.Find(bucket, out var entry) && !probation.Find(bucket, out entry)) return null;
            if (entry.Actions.Count != live.ActionCount || entry.HasNonPotionAction != live.HasNonPotionAction
                || entry.FutureSoldHp != live.FutureSoldHp || entry.PotionCount != live.PotionCount
                || entry.PotionStrategicCost != live.PotionStrategicCost
                || !SameCommitment(entry.Commitment, live.PowerCommitment))
            {
                ContextMiss++;
                Rejections++;
                return null;
            }
            if (solver.IlsBoundaryDifference(entry.Origin, live.Snapshot) is { } reason)
            {
                _lastMiss = reason;
                LedgerMiss++;
                Rejections++;
                return null;
            }
            foreach (var edge in entry.Edges)
                if (edge.Score.HasSimulator) { Rejections++; return null; }
            if (probation.Remove(bucket)) turns.Put(bucket, entry);
            Hits++;
            if (ReferenceEquals(entry.Key, key.Snapshot)) SameNode++;
            else if (!SamePrefix(entry.Actions, key)) Permutations++;
            var result = new List<SearchNode>(entry.Edges.Length);
            foreach (var edge in entry.Edges)
            {
                // Rebuild policy evidence and the full parent chain. A record "with"
                // would retain the source path's lazy materialized action array.
                // The next expansion rehydrates only its selected edge from the
                // receiving path's own checkpoint, including ordered history.
                var snapshot = edge.Score.CopyForCheckpoint();
                var child = edge.Action.Kind switch
                {
                    PlanActionKind.PlayCard => solver.CreatePlannedCardChildCore(live, edge.Action, snapshot, edge.Projection),
                    PlanActionKind.UsePotion => solver.CreatePlannedPotionChild(live, edge.Action, snapshot, edge.Projection),
                    PlanActionKind.EndTurn => solver.CreatePlannedEndTurnChild(live, edge.Action, snapshot, edge.Projection),
                    _ => throw new InvalidOperationException("Unexpected ILS turn action.")
                };
                if (child.IsTerminal || child.Turn > live.Turn)
                    child = child with { Outcome = CreateUncomparedTurnOutcome(child) };
                result.Add(child);
            }
            return result;
        }

        private static bool SameCommitment(PowerCommitment? a, PowerCommitment? b)
            => a == b || a != null && b != null && (a with { Cards = b.Cards }) == b
                && a.Cards.SequenceEqual(b.Cards);

        private static bool SamePrefix(IReadOnlyList<PlanAction> previous, SearchNode node)
        {
            for (int i = previous.Count - 1; i >= 0; --i, node = node.Parent!)
                if (!SameIlsMove(previous[i], node.Action)) return false;
            return true;
        }

        private sealed class Lru<TKey, TValue>(int capacity) where TKey : notnull where TValue : notnull
        {
            private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> entries = [];
            private readonly LinkedList<(TKey Key, TValue Value)> recent = [];
            public int Peak { get; private set; }

            public bool Find(TKey key, out TValue value)
            {
                if (!entries.TryGetValue(key, out var node)) { value = default!; return false; }
                recent.Remove(node);
                recent.AddFirst(node);
                value = node.Value.Value;
                return true;
            }

            public bool Remove(TKey key)
            {
                if (!entries.Remove(key, out var old)) return false;
                recent.Remove(old);
                return true;
            }

            public void Put(TKey key, TValue value)
            {
                if (!entries.TryGetValue(key, out var slot))
                {
                    if (entries.Count < capacity)
                    {
                        entries.Add(key, recent.AddFirst((key, value)));
                        Peak = Math.Max(Peak, entries.Count);
                        return;
                    }
                    slot = recent.Last!;
                    entries.Remove(slot.Value.Key);
                    entries.Add(key, slot);
                }
                recent.Remove(slot);
                slot.Value = (key, value);
                recent.AddFirst(slot);
            }
        }
    }

    private string IlsTurnCacheSummary { get; set; } = "";
    private void BeginIlsTurnCache()
    {
        if (!root.SupportsLocalLanes || root.CapturedCardCount > 160 || policy.VerifyIncrementalSearch
            || _ilsProofRootCards != null || policy.Diagnostics.PathObserver != null || policy.Ils is not { } options)
            return;
        bool boundaries = options.Enabled(IlsFeatures.Boundary), cuts = options.Enabled(IlsFeatures.Checkpoints);
        if (boundaries || cuts) _run.TurnCache = new(boundaries, cuts);
    }

    private void EndIlsTurnCache()
    {
        IlsTurnCacheSummary = _run.TurnCache?.Summary ?? "turn_boundary_tt_lookups=0 turn_boundary_tt_hits=0";
        _run.TurnCache = null;
    }

    private List<SearchNode> BuildIlsChildren(SearchNode key, SearchNode live, bool allowOptionalPotions = true)
    {
        var cache = _run.TurnCache;
        if (_run.Policy is { } prior) prior.Partial = false;
        if (cache == null) return BuildTrajectoryChildren(live, allowOptionalPotions: allowOptionalPotions, prior: _run.Policy);
        cancellationToken.ThrowIfCancellationRequested();
        bool boundary = cache.CanCompare(live);
        cache.RememberCut(key, live);
        if (boundary && cache.Reuse(this, key, live, allowOptionalPotions) is { } cached)
            return cached;

        int truncations = _run.ChoiceReplayBudgetExhaustions;
        int dropped = _run.ChoiceBranchesDroppedByBudget;
        var children = BuildTrajectoryChildren(live, allowOptionalPotions: allowOptionalPotions, prior: _run.Policy);
        if (boundary && _run.Policy is not { Partial: true }
            && truncations == _run.ChoiceReplayBudgetExhaustions && dropped == _run.ChoiceBranchesDroppedByBudget)
            cache.RememberExpansion(key, live, allowOptionalPotions, children);
        return children;
    }

    private string? IlsBoundaryDifference(SimulationSnapshot.Frozen origin, SimulationSnapshot right)
    {
        var left = origin.Score;
        var x = origin.Simulator;
        var y = right.Simulator;
        if (!(left.Turn == right.Turn && left.ShufflesCrossed == right.ShufflesCrossed
            && left.ProcessedEnemyDeaths.SetEquals(right.ProcessedEnemyDeaths)
            && left.CumulativePlayerHpLost == right.CumulativePlayerHpLost && left.RecoveredPlayerHp == right.RecoveredPlayerHp
            && left.PotionUseCount == right.PotionUseCount && left.PotionStrategicCost == right.PotionStrategicCost
            && left.ExplicitPotionStrategicCost == right.ExplicitPotionStrategicCost && left.GrowthRewards == right.GrowthRewards
            && left.RelicCounters == right.RelicCounters && left.HistoryEntryCount == right.HistoryEntryCount
            && x.ShuffleEventCount == y.ShuffleEventCount && x.IsInProgress && y.IsInProgress
            && !x.IsAboutToLose && !y.IsAboutToLose && x.History.GetCounters(_player) == y.History.GetCounters(_player)))
            return "resources";
        if (SimulatedCombatState.TurnBoundaryDifference(x, y, _player) is { } reason) return reason;
        // Full canonical text, not a second digest. Includes all ten RNG counters and words,
        // ordered piles, dynamic card/Power state, orbs, relics, private AI and current intent.
        return ContinuationStamp.CapturePredicted(_player, x, left.Turn)
            == ContinuationStamp.CapturePredicted(_player, y, right.Turn) ? null : "continuation";
    }
}
