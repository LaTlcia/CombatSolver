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
        private readonly List<int> remaining = [];
        private int pass;
        public bool Covered { get; private set; } = true;

        public IlsMoveSchedule(List<SearchNode> path, IlsPrefixTree tree)
        {
            for (int cut = 0; cut + 1 < path.Count; cut++)
            {
                if (!tree.TryGetChildren(path[cut], out var children)) { Covered = false; continue; }
                foreach (SearchNode child in children)
                {
                    // Every terminal sibling was submitted to the final selector on expansion.
                    if (ReferenceEquals(child, path[cut + 1]) || child.IsTerminal) continue;
                    alternatives.Add((cut, child));
                }
            }
        }

        public IlsMove? Next(Random random)
        {
            if (remaining.Count == 0)
            {
                if (pass == 3 || alternatives.Count == 0) return null;
                for (int i = 0; i < alternatives.Count; i++) remaining.Add(i);
                pass++;
            }
            int index = random.Next(remaining.Count);
            var (cut, node) = alternatives[remaining[index]];
            remaining[index] = remaining[^1];
            remaining.RemoveAt(remaining.Count - 1);
            return new IlsMove(cut, node, pass - 1);
        }
    }
}
