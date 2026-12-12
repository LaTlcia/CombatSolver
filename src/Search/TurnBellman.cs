namespace CombatSolver;

internal sealed class TurnBellman<T> where T : class
{
    private readonly Dictionary<T, T> parentByChild = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<T, WinCost> best = new(ReferenceEqualityComparer.Instance);

    public int Updates { get; private set; }
    public WinCost? Best(T node) => best.TryGetValue(node, out var value) ? value : null;

    public List<T> PathTo(T node)
    {
        List<T> path = [];
        for (T? current = node; current != null; parentByChild.TryGetValue(current, out current))
            path.Add(current);
        path.Reverse();
        return path;
    }

    public WinCost? NearbyWitness(T node, T turnParent, out bool withinBranch)
    {
        for (T? current = node; current != null && !ReferenceEquals(current, turnParent);
             parentByChild.TryGetValue(current, out current))
        {
            if (!best.TryGetValue(current, out var witness)) continue;
            withinBranch = true;
            return witness;
        }
        withinBranch = false;
        return Best(turnParent);
    }

    public void Link(T parent, T child)
    {
        if (parentByChild.TryGetValue(child, out var previous))
        {
            if (!ReferenceEquals(previous, parent))
                throw new InvalidOperationException("A turn prefix has two parents.");
            return;
        }
        for (T? ancestor = parent; ancestor != null; parentByChild.TryGetValue(ancestor, out ancestor))
            if (ReferenceEquals(ancestor, child))
                throw new InvalidOperationException("A turn prefix cannot be its own ancestor.");

        parentByChild.Add(child, parent);
        if (best.TryGetValue(child, out var witness)) RecordWitness(parent, witness);
    }

    public void RecordWitness(T node, WinCost cost)
    {
        for (T? current = node; current != null; parentByChild.TryGetValue(current, out current))
        {
            if (best.TryGetValue(current, out var known) && known.CompareTo(cost) <= 0) break;
            best[current] = cost;
            Updates++;
        }
    }
}
