namespace CombatSolver;

// A bounded Pareto archive for repairs only. Each axis keeps its lexicographic
// maximum with the other two axes as tie breakers. A dominated point therefore
// cannot hold any slot, including when a later proposal ties the leading axis.
internal sealed class IlsFailureFrontier<T> where T : class
{
    internal readonly record struct Point(int Survival, int Remaining, int Engine, int Price)
    {
        internal (long, long, long, long) Rank(int axis) => axis switch
        {
            0 => (Survival, -(long)Remaining, Engine, -(long)Price),
            1 => (-(long)Remaining, Engine, Survival, -(long)Price),
            _ => (Engine, Survival, -(long)Remaining, -(long)Price)
        };
    }

    private readonly (Point Value, T? Path)[] _leaders = new (Point, T?)[3];
    private int _cursor, _admissions, _draws;
    internal string Summary => $"failure_admissions={_admissions} failure_repairs={_draws}";

    internal void Offer(Point point, T path)
    {
        bool added = false;
        for (int i = 0; i < _leaders.Length; i++)
        {
            ref var best = ref _leaders[i];
            if (best.Path != null && point.Rank(i).CompareTo(best.Value.Rank(i)) <= 0) continue;
            best = (point, path);
            added = true;
        }
        if (added) _admissions++;
    }

    internal T? Alternate(T incumbent)
    {
        for (int i = 0; i < _leaders.Length; i++)
        {
            var path = _leaders[_cursor].Path;
            _cursor = (_cursor + 1) % _leaders.Length;
            if (path == null || ReferenceEquals(path, incumbent)) continue;
            _draws++;
            return path;
        }
        return null;
    }

    internal void Reset()
    {
        Array.Clear(_leaders);
        _cursor = 0;
    }
}
