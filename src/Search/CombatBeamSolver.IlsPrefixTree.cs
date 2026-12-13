namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // Identity is the generated edge on this exact ordered prefix. A different action
    // reaching an equal state is deliberately a different key. No simulator is pinned.
    private sealed class IlsPrefixTree(bool collectProof, int maxEdges = 2048)
    {
        private readonly Dictionary<SearchNode, List<SearchNode>> childrenByParent = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<SearchNode> complete = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<SearchNode, int> floors = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<SearchNode, SearchNode>? proofParents = collectProof
            ? new(ReferenceEqualityComparer.Instance) : null;
        private int edges;

        public List<SearchNode> ProofPath(SearchNode leaf)
        {
            List<SearchNode> path = [leaf];
            while (proofParents!.TryGetValue(path[^1], out var parent)) path.Add(parent);
            path.Reverse();
            return path;
        }
        public bool CollectProof => collectProof;
        public bool Full { get; private set; }
        public int Count => childrenByParent.Count;
        public bool TryGetChildren(SearchNode node, out List<SearchNode> children)
            => childrenByParent.TryGetValue(node, out children!);
        public bool HasCompleteExpansion(SearchNode node) => complete.Contains(node);
        public int? GetStrategicFloor(SearchNode node) => floors.TryGetValue(node, out int value) ? value : null;

        public void Remember(CombatBeamSolver solver, SearchNode key, SearchNode live, List<SearchNode> children)
        {
            if (Full) return;
            if (edges + Math.Max(1, children.Count) > maxEdges) { Full = true; return; }
            edges += Math.Max(1, children.Count);
            childrenByParent.Add(key, children);
            if (!collectProof) return;
            foreach (SearchNode child in children) proofParents![child] = key;
            if (!solver.IsCompleteIlsExpansion(live, children)) return;
            complete.Add(key);
            foreach (SearchNode child in children)
            {
                if (!child.IsTerminal && solver.IlsStrategicFloor(child) is { } floor)
                    floors[child] = floor;
            }
        }
    }

    private readonly record struct IlsMove(int Cut, SearchNode Alternative, int Style);

    // A deterministic repair depends on the incumbent suffix, the alternative and
    // the style. For a stable incumbent, schedule each such proposal at most once.
    private sealed class IlsMoveSchedule
    {
        private readonly List<(int Cut, SearchNode Node)> alternatives = [];
        private readonly AdaptiveIlsSchedule.RepairOrder order;
        private readonly byte[] visited;
        private readonly int[] offsets, remaining;
        private readonly int[] totals = new int[3];
        private readonly bool uniformCuts;
        public bool Covered { get; private set; } = true;

        public IlsMoveSchedule(List<SearchNode> path, IlsPrefixTree tree, bool interleave, bool protectNarrowCuts = false)
        {
            offsets = new int[path.Count];
            remaining = new int[path.Count * 3];
            for (int cut = 0; cut + 1 < path.Count; cut++)
            {
                offsets[cut] = alternatives.Count;
                if (!tree.TryGetChildren(path[cut], out var children)) { Covered = false; continue; }
                int count = 0;
                PlanAction? previous = null;
                foreach (SearchNode child in children)
                {
                    // Every terminal sibling was submitted to the final selector on expansion.
                    if (ReferenceEquals(child, path[cut + 1]) || child.IsTerminal) continue;
                    if (previous == null || !SameIlsDescriptor(child.Action!, previous)) count++;
                    else if (protectNarrowCuts && !uniformCuts && CardChoiceSupport.SelectsDiscard(child.Action!))
                        uniformCuts = true;
                    previous = child.Action;
                    alternatives.Add((cut, child));
                }
                remaining.AsSpan(cut * 3, 3).Fill(count);
                totals[0] += count;
            }
            offsets[^1] = alternatives.Count;
            totals[1] = totals[2] = totals[0];
            visited = new byte[alternatives.Count];
            order = new(alternatives.Count, interleave, Draw);
        }

        private int Draw(Random random, int style)
        {
            // Multiple discard outcomes can dominate an entire cycle. Rescue
            // protects narrow cuts on such paths. Else weight distinct moves.
            int ticket = uniformCuts ? 0 : random.Next(totals[style]);
            byte mask = (byte)(1 << style);
            int selected = -1, active = 0;
            bool lastChoice = false;
            for (int cut = 0; cut + 1 < offsets.Length; cut++)
            {
                int count = remaining[3 * cut + style];
                if (count == 0) continue;
                if (uniformCuts)
                {
                    if (++active > 1 && random.Next(active) != 0) continue;
                }
                else if ((ticket -= count) >= 0) continue;
                IlsActionDraw draw = default;
                for (int i = offsets[cut]; i < offsets[cut + 1]; i++)
                {
                    if ((visited[i] & mask) != 0) continue;
                    if (draw.Consider(alternatives[i].Node.Action!, random)) selected = i;
                }
                lastChoice = draw.SelectedChoices == 1;
                if (!uniformCuts) break;
            }
            if (lastChoice)
            {
                remaining[3 * alternatives[selected].Cut + style]--;
                totals[style]--;
            }
            visited[selected] |= mask;
            return selected;
        }

        public IlsMove? Next(Random random)
        {
            if (order.Next(random) is not { } move) return null;
            var (cut, node) = alternatives[move.Alternative];
            return new IlsMove(cut, node, move.Style);
        }
    }
}
