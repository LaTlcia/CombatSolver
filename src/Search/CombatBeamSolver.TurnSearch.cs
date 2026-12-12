namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // A cursor stays alive between repairs. Pending work holds only ordered path metadata.
    private sealed class TurnSearch
    {
        private const int MaxEdges = 16384;
        private sealed class Cursor(SearchNode start)
        {
            public SearchNode Start { get; } = start;
            public Stack<SearchNode> Pending { get; } = new([start]);
            public bool Covered { get; set; } = true;
        }

        private readonly SearchNode rootNode;
        private readonly Cursor opening;
        private readonly TurnFrontier[] layers;
        private readonly Cursor?[] expanded = new Cursor?[2];
        private readonly TurnBellman<SearchNode> values = new();
        private readonly HashSet<SearchNode> registered = new(ReferenceEqualityComparer.Instance);
        private readonly bool feedback;
        private int nextLayer, repairLayer;
        private readonly Queue<SearchNode>[] pendingRepairs = [new(), new(), new()];
        internal int DfsParents, OpenParents, PartialParents, Edges, Repairs, Admitted, horizonCuts;
        internal long DfsActions, RepairActions, ProofActions;
        internal bool Capped { get; private set; }

        internal TurnSearch(SearchNode root, IlsOptions options)
        {
            rootNode = root;
            opening = new(root);
            feedback = options.TurnFeedback;
            layers = [new(options.TurnWidth), new(options.TurnWidth)];
            registered.Add(root);
        }

        internal void Link(SearchNode parent, SearchNode child)
        {
            if (registered.Contains(child)) return;
            if (!registered.Contains(parent)) return;
            if (Edges >= MaxEdges) { Capped = true; return; }
            registered.Add(child);
            Edges++;
            values.Link(parent, child);
        }

        internal void Win(SearchNode node, WinCost cost)
        {
            if (registered.Contains(node)) values.RecordWitness(node, cost);
        }

        internal List<SearchNode>? Path(SearchNode node) => registered.Contains(node) ? values.PathTo(node) : null;
        internal bool OpeningComplete => !Capped && opening.Covered && opening.Pending.Count == 0;
        internal bool HasWork => !Capped && (opening.Pending.Count != 0
            || expanded.Any(c => c?.Pending.Count > 0) || layers.Any(l => l.Count > 0));

        // Alternate across turn depths. A large first turn cannot starve deeper repairs.
        internal void Advance(int parents, Func<bool> stop,
            Func<SearchNode, (List<SearchNode>? Children, bool Complete)> expand, int actionLimit)
        {
            for (int i = 0; i < parents && !stop() && HasWork; i++)
            {
                Cursor? cursor = null;
                for (int k = 0; k < 3 && cursor == null; k++)
                {
                    int layer = nextLayer++ % 3;
                    if (layer == 0)
                    {
                        if (opening.Pending.Count != 0) cursor = opening;
                        continue;
                    }
                    int index = layer - 1;
                    if (expanded[index]?.Pending.Count is not > 0)
                    {
                        var candidate = layers[index].Take(values, feedback);
                        if (candidate != null) pendingRepairs[index].Enqueue(candidate);
                        expanded[index] = candidate == null ? null : new(candidate);
                    }
                    cursor = expanded[index];
                }
                if (cursor == null) break;
                SearchNode key = cursor.Pending.Peek();
                if (key.ActionCount >= actionLimit)
                {
                    cursor.Covered = false;
                    horizonCuts++;
                    cursor.Pending.Pop();
                    continue;
                }
                var (children, complete) = expand(key);
                if (children == null) break;
                cursor.Pending.Pop();
                DfsParents++;
                if (ReferenceEquals(cursor, opening)) OpenParents++;
                if (!complete) { cursor.Covered = false; PartialParents++; }
                try
                {
                    for (int j = children.Count - 1; j >= 0; j--)
                    {
                        SearchNode child = children[j];
                        if (child.HasPredictionRisk || child.BoundaryReason != SearchBoundaryReason.None)
                            cursor.Covered = false;
                        if (child.IsTerminal || child.HasPredictionRisk || !registered.Contains(child)) continue;
                        if (!TurnAdvanced(key, child)) { cursor.Pending.Push(child); continue; }
                        int next = child.Snapshot.Turn - rootNode.Snapshot.Turn - 1;
                        if ((uint)next < (uint)layers.Length)
                        {
                            layers[next].Add(child, cursor.Start);
                            Admitted++;
                        }
                        else if (next == layers.Length) pendingRepairs[next].Enqueue(child);
                    }
                }
                finally { ReleaseDroppedSnapshots(children, []); }
            }
        }

        // Repair starts remain available after the DFS cursor is resumed or exhausted.
        internal List<SearchNode>? TakeRepair()
        {
            for (int k = 0; k < pendingRepairs.Length; k++)
            {
                int index = repairLayer++ % pendingRepairs.Length;
                if (pendingRepairs[index].TryDequeue(out var anchor))
                {
                    Repairs++;
                    return values.PathTo(anchor);
                }
            }
            return null;
        }

        internal bool HasRepairs => pendingRepairs.Any(queue => queue.Count > 0);

        internal string Summary => $"t1_complete={OpeningComplete} " +
            $"t1_pending={opening.Pending.Count} t1_parents={OpenParents} dfs_parents={DfsParents} partial_parents={PartialParents} " +
            $"action_horizon_cuts={horizonCuts} cap={Capped} admitted={Admitted} deferred={layers.Sum(l => l.DeferredCount)} " +
            $"refills={layers.Sum(l => l.Refills)} feedback={feedback} feedback_picks={layers.Sum(l => l.FeedbackPicks)} " +
            $"updates={values.Updates} repairs={Repairs} dfs_transitions={DfsActions} ils_transitions={RepairActions} proof_transitions={ProofActions}";
    }
}
