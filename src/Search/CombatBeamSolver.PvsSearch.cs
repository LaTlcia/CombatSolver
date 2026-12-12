using System.Diagnostics;

namespace CombatSolver;

internal sealed record PvsOptions(int MaxDepth, bool FullWidth);

internal sealed partial class CombatBeamSolver
{
    private SearchBoundaryReason _pvsFrontierBoundary;

    // Integer utility for the depth-limited tree. All edges belong to the same player.
    // The shared final selector compares concrete routes, including tied wins and potion policy.
    private long PvsValue(SearchNode node)
    {
        const long band = 1L << 48;
        if (IsSimulatedVictory(node))
        {
            long hpCost = (long)Math.Clamp(TrajectoryCost(node), -1_000_000, 1_000_000);
            return band - hpCost * 1_000_000 - Math.Clamp(node.Turn, 0, 999_999);
        }
        long score = (long)Math.Round(Math.Clamp(node.Score, -1e12, 1e12));
        if (node.Snapshot.PlayerDead) return -2 * band + score;
        if (node.HasPredictionRisk || node.BoundaryReason != SearchBoundaryReason.None) return -band + score;
        return score;
    }

    private bool RunPvs(List<SearchNode> initial, List<SearchNode> completed,
        Stopwatch clock, ref SearchNode fallback, Func<SearchNode, bool> hpTarget,
        Func<SearchNode, int, int, bool> beforeParent, Action<SearchNode, int, int> afterParent,
        Action<SearchNode> observeBoundary, out bool targetReached, out int turnLayers)
    {
        PvsOptions options = policy.Pvs!;
        SearchNode[] seeds = initial.ToArray();
        initial.Clear();
        var edges = new Dictionary<SearchNode, List<SearchNode>>(ReferenceEqualityComparer.Instance);
        // Preserve a few live forks for DFS. All other memoized nodes carry immutable
        // path metadata and are rehydrated on first expansion.
        var recent = new Queue<SimulationSnapshot>();
        var liveSnapshots = new HashSet<SimulationSnapshot>(ReferenceEqualityComparer.Instance);
        var lastScores = new long?[seeds.Length];
        int open = seeds.Count(n => !n.IsTerminal), edgeCount = 0, maxTurn = _startTurnNumber;
        int completeDepth = 0;
        long? value = null, firstWin = null;
        bool target = false, interrupted = false, cacheLimit = false;
        SearchNode bestPartial = fallback;
        SearchNode? principalLeaf = null;
        var engines = seeds.Select(_ => new PvsWindowSearch<SearchNode>(
            Children, n => n.IsTerminal, PvsValue, Stop, options.FullWidth)).ToArray();
        try
        {
            foreach (SearchNode seed in seeds)
                if (seed.IsTerminal) Observe(seed);
            for (int depth = 1; depth <= options.MaxDepth && open > 0 && !Stop(); depth++)
            {
                long? bestRootScore = null;
                SearchNode? bestLeaf = null;
                bool done = true;
                for (int i = 0; i < seeds.Length; i++)
                {
                    var engine = engines[i];
                    var iteration = engine.Deepen(seeds[i], depth, lastScores[i]);
                    if (iteration == null) { done = false; break; }
                    lastScores[i] = iteration.Value;
                    if (bestRootScore == null || iteration.Value > bestRootScore.Value)
                    {
                        bestRootScore = iteration.Value;
                        bestLeaf = engine.PrincipalLeaf(seeds[i], depth);
                    }
                }
                if (!done) break;
                completeDepth = depth;
                value = bestRootScore;
                principalLeaf = bestLeaf;
            }
        }
        finally
        {
            foreach (SimulationSnapshot snapshot in recent) snapshot.ReleaseSimulator();
            foreach (SearchNode seed in seeds) seed.Snapshot.ReleaseSimulator();
        }
        bool timed = clock.ElapsedMilliseconds >= _profile.SoftTimeBudgetMilliseconds;
        targetReached = target;
        turnLayers = maxTurn - _startTurnNumber;
        fallback = principalLeaf is { ActionCount: > 0 } ? principalLeaf : bestPartial;
        if (open > 0 && !target && !fallback.IsTerminal && fallback.ActionCount > 0)
            completed.Add(fallback);
        _pvsFrontierBoundary = cacheLimit || completeDepth >= options.MaxDepth
            ? SearchBoundaryReason.NodeLimit : SearchBoundaryReason.NoCards;
        string stop = target ? "target" : interrupted ? "interrupted" : timed ? "time" : cacheLimit ? "prefix_limit"
            : _run.Expanded >= _profile.MaxExpandedNodes ? "nodes" : open == 0 ? "generated_tree_complete" : "depth";
        policy.Diagnostics.Info($"[CombatSolver/Test] PVS_RUN depth={completeDepth} value={value} full_width={options.FullWidth} " +
            $"first_win_transitions={firstWin} null_probes={engines.Sum(engine => engine.NullProbes)} researches={engines.Sum(engine => engine.Researches)} " +
            $"fail_low={engines.Sum(engine => engine.FailLow)} fail_high={engines.Sum(engine => engine.FailHigh)} prefixes={edges.Count} stop={stop}");
        return timed || interrupted;

        bool Stop()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return target || interrupted || cacheLimit || _run.Expanded >= _profile.MaxExpandedNodes
                || clock.ElapsedMilliseconds >= _profile.SoftTimeBudgetMilliseconds;
        }

        IReadOnlyList<SearchNode>? Children(SearchNode key)
        {
            if (edges.TryGetValue(key, out var cached)) return cached;
            if (Stop()) return null;
            if (edgeCount >= 32_768) { cacheLimit = true; return null; }
            SearchNode live = RefreshReleasedFallback(key);
            try
            {
                if (live.StateKey != key.StateKey) throw new InvalidOperationException("PVS prefix replay changed the state.");
                if (!beforeParent(live, open, completed.Count)) { interrupted = true; return null; }
                List<SearchNode> children = BuildTrajectoryChildren(live);
                try
                {
                    foreach (SearchNode child in children) Observe(child);
                    // Supply a deterministic tactical order before the previous PV takes precedence.
                    children.Sort((a, b) => PvsValue(b).CompareTo(PvsValue(a)));
                    edges.Add(key, children);
                    edgeCount += children.Count;
                    open += children.Count(n => !n.IsTerminal) - 1;
                    afterParent(live, open, completed.Count);
                    foreach (SearchNode child in children)
                    {
                        if (child.IsTerminal) { child.Snapshot.ReleaseSimulator(); continue; }
                        if (!liveSnapshots.Add(child.Snapshot)) continue;
                        recent.Enqueue(child.Snapshot);
                        if (recent.Count > 16)
                        {
                            SimulationSnapshot oldest = recent.Dequeue();
                            liveSnapshots.Remove(oldest);
                            oldest.ReleaseSimulator();
                        }
                    }
                    return children;
                }
                catch { ReleaseDroppedSnapshots(children, []); throw; }
            }
            finally { live.Snapshot.ReleaseSimulator(); }
        }

        void Observe(SearchNode child)
        {
            maxTurn = Math.Max(maxTurn, child.Turn);
            if (!child.IsTerminal && child.ActionCount > 0 && (bestPartial.ActionCount == 0 || child.Score > bestPartial.Score))
                bestPartial = child;
            if (child.IsTerminal || child.Turn > child.Parent?.Turn) observeBoundary(child);
            if (!child.IsTerminal) return;
            completed.Add(child);
            if (IsSimulatedVictory(child)) firstWin ??= policy.ReplayWork?.Total;
            target |= hpTarget(child);
        }
    }
}
