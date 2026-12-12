using System.Runtime.CompilerServices;

namespace CombatSolver;

internal sealed record PvsIteration(long Value);

/// <summary>Fail-soft principal-variation search on a deterministic tree of player decisions.
/// All levels maximize. Nodes must retain the same legal successors and score for the request.</summary>
internal sealed class PvsWindowSearch<T>(
    Func<T, IReadOnlyList<T>?> children,
    Func<T, bool> terminal,
    Func<T, long> evaluate,
    Func<bool> stop,
    bool fullWidth = false) where T : class
{
    // The open window must contain both Int64 extrema; alpha + 1 must always be representable.
    private static readonly Int128 Bottom = (Int128)long.MinValue - 1;
    private static readonly Int128 Top = (Int128)long.MaxValue + 1;
    private readonly record struct Key(T Node, int Depth);
    private sealed class ByIdentity : IEqualityComparer<Key>
    {
        public bool Equals(Key a, Key b) => a.Depth == b.Depth && ReferenceEquals(a.Node, b.Node);
        public int GetHashCode(Key key) => HashCode.Combine(RuntimeHelpers.GetHashCode(key.Node), key.Depth);
    }
    private readonly record struct Bounds(long Lower, long Upper, T? Move, T? Leaf);
    private static readonly ByIdentity Comparer = new();
    private Dictionary<Key, Bounds> current = new(Comparer);
    private Dictionary<Key, Bounds>? previous;
    private T? activeRoot;
    private int activeDepth = -1;
    private bool completed;
    private T? publishedRoot, publishedLeaf;
    private int publishedDepth = -1;

    internal T PrincipalLeaf(T root, int depth)
        => ReferenceEquals(publishedRoot, root) && depth == publishedDepth && publishedLeaf != null
            ? publishedLeaf : throw new InvalidOperationException("No complete principal leaf for this root and depth.");

    public long NullProbes { get; private set; }
    public long Researches { get; private set; }
    public long FailHigh { get; private set; }
    public long FailLow { get; private set; }

    internal PvsIteration? Deepen(T root, int depth, long? expected)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(depth);
        if (stop()) return null;
        if (!ReferenceEquals(root, activeRoot) || depth != activeDepth)
        {
            previous = ReferenceEquals(root, activeRoot) && depth - 1 == activeDepth && completed
                ? current : null;
            current = new(Comparer);
            activeRoot = root;
            activeDepth = depth;
            completed = false;
        }

        Int128 alpha = Bottom, beta = Top, radius = 1;
        if (!fullWidth && expected is long guess)
        {
            alpha = (Int128)guess - radius;
            beta = (Int128)guess + radius;
        }
        while (!stop())
        {
            long? found = fullWidth ? SearchFull(root, depth) : Search(root, depth, alpha, beta);
            if (found is not long value || stop()) return null;
            if (value <= alpha)
            {
                FailLow++;
                radius *= 2;
                alpha = Int128.Max(Bottom, (Int128)value - radius);
            }
            else if (value >= beta)
            {
                FailHigh++;
                radius *= 2;
                beta = Int128.Min(Top, (Int128)value + radius);
            }
            else
            {
                Bounds exact = current[new(root, depth)];
                if (exact.Lower != value || exact.Upper != value || exact.Leaf == null)
                    throw new InvalidOperationException("PVS exact root lacks a matching witnessed leaf.");
                publishedRoot = root;
                publishedDepth = depth;
                publishedLeaf = exact.Leaf;
                completed = true;
                return new(value);
            }
        }
        return null;
    }

    private long? Search(T node, int depth, Int128 alpha, Int128 beta)
    {
        if (stop()) return null;
        var key = new Key(node, depth);
        if (!current.TryGetValue(key, out Bounds bounds))
            bounds = new(long.MinValue, long.MaxValue, null, null);
        else if (bounds.Lower == bounds.Upper || bounds.Lower >= beta)
            return bounds.Lower;
        else if (bounds.Upper <= alpha)
            return bounds.Upper;

        if (depth == 0 || terminal(node)) return ScoreLeaf(key);
        IReadOnlyList<T>? moves = children(node);
        if (moves == null || stop()) return null;
        if (moves.Count == 0) return ScoreLeaf(key);
        int first = PreviousMoveIndex(key, moves);
        Int128 originalAlpha = alpha;
        long best = long.MinValue;
        long witnessed = bounds.Lower;
        T? witnessingMove = bounds.Move, witness = bounds.Leaf;
        for (int order = 0; order < moves.Count; order++)
        {
            // Try the previous iteration's principal move, then all remaining moves in their original order.
            int index = order == 0 ? first : order <= first ? order - 1 : order;
            T child = moves[index];
            long? score;
            if (order == 0)
                score = Search(child, depth - 1, alpha, beta);
            else
            {
                NullProbes++;
                score = Search(child, depth - 1, alpha, alpha + 1);
                if (score.HasValue && score.Value > alpha && score.Value < beta)
                {
                    Researches++;
                    score = Search(child, depth - 1, alpha, beta);
                }
            }
            if (score is not long value || stop()) return null;
            best = Math.Max(best, value);
            Bounds childBounds = current[new(child, depth - 1)];
            if (witness == null || childBounds.Lower > witnessed)
            {
                witnessed = childBounds.Lower;
                witness = childBounds.Leaf;
                witnessingMove = child;
            }
            if (best >= beta) break;
            alpha = Int128.Max(alpha, best);
        }
        // Outside the original window this result is one-sided. Preserve the opposite
        // bound from any earlier completed probe, even when an aspiration retry was needed.
        long upper = best >= beta ? bounds.Upper : Math.Min(bounds.Upper, best);
        if (witness == null || witnessed > upper || (best > originalAlpha && best < beta && witnessed != best))
            throw new InvalidOperationException("Inconsistent PVS witness or bound.");
        current[key] = new(witnessed, upper, witnessingMove, witness);
        return best;
    }

    private int PreviousMoveIndex(Key key, IReadOnlyList<T> moves)
    {
        if (previous != null && previous.TryGetValue(new(key.Node, key.Depth - 1), out Bounds prior)
            && prior.Lower == prior.Upper && prior.Move != null)
        {
            for (int i = 0; i < moves.Count; i++)
                if (ReferenceEquals(moves[i], prior.Move)) return i;
        }
        return 0;
    }

    private long? ScoreLeaf(Key key)
    {
        long value = evaluate(key.Node);
        if (stop()) return null;
        current[key] = new(value, value, null, key.Node);
        return value;
    }

    // The reference traversal visits every legal sibling. It never uses aspiration,
    // principal-move ordering, null-window probes, or one-sided bounds.
    private long? SearchFull(T node, int depth)
    {
        if (stop()) return null;
        var key = new Key(node, depth);
        if (current.TryGetValue(key, out Bounds exact)) return exact.Lower;
        if (depth == 0 || terminal(node)) return ScoreLeaf(key);
        IReadOnlyList<T>? moves = children(node);
        if (moves == null || stop()) return null;
        if (moves.Count == 0) return ScoreLeaf(key);
        long best = long.MinValue;
        T? witness = null, bestMove = null;
        foreach (T child in moves)
        {
            if (SearchFull(child, depth - 1) is not long score || stop()) return null;
            if (witness == null || score > best)
            {
                best = score;
                bestMove = child;
                witness = current[new(child, depth - 1)].Leaf;
            }
        }
        current[key] = new(best, best, bestMove, witness);
        return best;
    }
}
