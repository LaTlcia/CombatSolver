namespace CombatSolver;

// One serial search lane owns this cache. A key's parent is an exact branch instance.
// Store only settled actions that consumed no search RNG. The queue limits pinned shadows.
internal sealed class TeamActionCache(int capacity = 128)
{
    private readonly Dictionary<(TeamNativePotionBranch Parent, TeamAction Action), TeamNativePotionBranch> _settled = new();
    private readonly Queue<(TeamNativePotionBranch Parent, TeamAction Action)> _order = new();

    internal bool Enabled => capacity > 0;
    internal List<TeamPausePosition>? PauseLog { get; init; }
    internal int Starts { get; private set; }
    internal int Resumes { get; private set; }
    internal void RecordStart() => Starts++;
    internal void RecordResume() => Resumes++;
    internal int Hits { get; private set; }
    internal int Forks { get; private set; }
    internal int PeakEntries { get; private set; }
    internal void RecordFork() => Forks++;

    internal bool TryGet(TeamNativePotionBranch parent, TeamAction action, out TeamNativePotionBranch child)
    {
        if (_settled.TryGetValue((parent, action), out var saved))
        {
            Hits++;
            child = saved.FreshSearchView();
            return true;
        }
        child = null!;
        return false;
    }

    internal void Remember(TeamNativePotionBranch parent, TeamAction action, TeamNativePotionBranch child)
    {
        if (_order.Count == capacity) _settled.Remove(_order.Dequeue());
        var key = (parent, action);
        _settled.Add(key, child.FreshSearchView());
        _order.Enqueue(key);
        PeakEntries = Math.Max(PeakEntries, _order.Count);
    }
}
