namespace CombatSolver;

/// <summary>Request-wide action attempts at the simulator boundary, including root replays.</summary>
internal sealed class SearchReplayWork
{
    private long fromRoot, fromFork, resumed;
    public long FromRoot => Interlocked.Read(ref fromRoot);
    public long FromFork => Interlocked.Read(ref fromFork);
    public long Resumed => Interlocked.Read(ref resumed);
    public long Total => FromRoot + FromFork + Resumed;

    public void RecordAction(bool rootReplay)
    {
        if (rootReplay) Interlocked.Increment(ref fromRoot);
        else Interlocked.Increment(ref fromFork);
    }

    public void RecordResumption() => Interlocked.Increment(ref resumed);
}
