using System.Diagnostics;

namespace CombatSolver;

internal enum WorkerStage { Requested, Admitted, ProcessStarted, RootRestored, SearchStarted, Completed }

// One producer per stage. Elapsed times are measured from the parent request for that child.
internal sealed class WorkerTrace
{
    private readonly long _origin = Stopwatch.GetTimestamp();
    private readonly long[] _times = new long[6];
    private int _stage, _improved, _processId;
    private long _warmDispatch;

    internal void ProcessStarted(int processId)
    {
        Volatile.Write(ref _processId, processId);
        Advance(WorkerStage.ProcessStarted);
    }

    internal void WarmDispatched() => Interlocked.Exchange(ref _warmDispatch, Stopwatch.GetTimestamp() - _origin);
    private long _transitions;
    private string? _failure;

    internal void Advance(WorkerStage stage)
    {
        int index = (int)stage;
        if (Volatile.Read(ref _stage) != index - 1) return;
        _times[index] = Stopwatch.GetTimestamp() - _origin;
        Volatile.Write(ref _stage, index);
    }

    internal void Fail(string reason) => Interlocked.CompareExchange(ref _failure, reason, null);
    internal void Report(long count) => Interlocked.Exchange(ref _transitions, count);
    internal void Contributed() => Volatile.Write(ref _improved, 1);
    internal WorkerSample Read()
    {
        int stage = Volatile.Read(ref _stage);
        long warm = Interlocked.Read(ref _warmDispatch);
        double Ms(int i) => i > stage ? 0 : _times[i] * 1000d / Stopwatch.Frequency;
        return new((WorkerStage)stage, Ms(1), Ms(2), Ms(3), Ms(4), Ms(5),
            Interlocked.Read(ref _transitions), Volatile.Read(ref _improved) != 0, Volatile.Read(ref _failure),
            warm > 0, warm * 1000d / Stopwatch.Frequency, Volatile.Read(ref _processId));
    }
}

internal sealed record WorkerSample(WorkerStage Stage, double AdmittedMs, double ProcessStartedMs,
    double RootRestoredMs, double SearchStartedMs, double CompletedMs, long Transitions, bool Improved, string? Failure,
    bool WarmReused = false, double WarmDispatchMs = 0, int ProcessId = 0);

internal sealed record WorkerSnapshot(long Id, string Kind, int LaneCount, double StartupMs, long LaneTransitions, int Verified,
    int LaneImprovements, WorkerSample[] Children, long[] PerLane)
{
    internal string? LaneSummary { get; init; }
    public int Requested => Children.Length;
    public int Admitted => Count(WorkerStage.Admitted);
    public int ProcessStarted => Count(WorkerStage.ProcessStarted);
    public int WarmReused => Children.Count(x => x.WarmReused);
    public double WarmDispatchMs => Children.Length == 0 ? 0 : Children.Max(x => x.WarmDispatchMs);
    public int RootRestored => Count(WorkerStage.RootRestored);
    public int SearchStarted => Count(WorkerStage.SearchStarted);
    public int Completed => Count(WorkerStage.Completed);
    public int Improvements => Children.Count(x => x.Improved);
    public long Transitions => Children.Sum(x => x.Transitions);
    private int Count(WorkerStage stage) => Children.Count(x => x.Stage >= stage);
    public override string ToString() =>
        $"request={Id} kind={Kind} inProcessLanes={LaneCount} startupMs={StartupMs:F2} laneTransitions={LaneTransitions} perLane=[{string.Join(',', PerLane)}] verified={Verified} laneImprovements={LaneImprovements} " +
        $"requestedWorkers={Requested} admitted={Admitted} processStarted={ProcessStarted} rootRestored={RootRestored} searchStarted={SearchStarted} completed={Completed} " +
        $"warmReused={WarmReused} warmDispatchMs={WarmDispatchMs:F2} workerTransitions={Transitions} workerImprovements={Improvements} stages_ms=[{string.Join(" | ", Children.Select(c =>
            $"pid={c.ProcessId} warmDispatchMs={c.WarmDispatchMs:F2} {c.AdmittedMs:F1}/{c.ProcessStartedMs:F1}/{c.RootRestoredMs:F1}/{c.SearchStartedMs:F1}/{c.CompletedMs:F1} {c.Stage} {c.Failure}"))}]" +
        (LaneSummary == null ? "" : $" {LaneSummary}");
}

internal sealed class WorkerActivity
{
    private static readonly Lock HistoryGate = new();
    private static readonly Queue<WorkerActivity> History = new();
    private static long _next;
    private readonly Lock _gate = new();
    private readonly List<WorkerTrace> _workers = [];
    private int _lanes, _verified, _improved;
    private string? _laneSummary;
    private readonly long[] _laneWork = new long[4];
    internal long Id { get; }
    internal string Kind { get; }

    internal WorkerActivity(string kind)
    {
        Kind = kind;
        lock (HistoryGate)
        {
            Id = ++_next;
            History.Enqueue(this);
            if (History.Count > 32) History.Dequeue();
        }
    }

    internal static WorkerSnapshot Latest
    {
        get
        {
            lock (HistoryGate)
                return History.LastOrDefault()?.Snapshot() ?? new(0, "", 0, 0, 0, 0, 0, [], []);
        }
    }

    internal static WorkerSnapshot? Find(long id)
    {
        lock (HistoryGate) return History.FirstOrDefault(x => x.Id == id)?.Snapshot();
    }

    internal static WorkerSnapshot? LatestFor(bool team)
    {
        lock (HistoryGate)
            return History.LastOrDefault(x => x.Kind.StartsWith("team", StringComparison.Ordinal) == team)?.Snapshot();
    }

    internal WorkerTrace Request()
    {
        var child = new WorkerTrace();
        lock (_gate) _workers.Add(child);
        return child;
    }
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _lastLane;
    internal void EnterLane()
    {
        Interlocked.Increment(ref _lanes);
        long elapsed = Stopwatch.GetTimestamp() - _started;
        long prior;
        do { prior = Volatile.Read(ref _lastLane); }
        while (elapsed > prior && Interlocked.CompareExchange(ref _lastLane, elapsed, prior) != prior);
    }
    internal void AddTransitions(long count, int lane = 0) => Interlocked.Add(ref _laneWork[lane], count);
    internal void Verified() => Interlocked.Increment(ref _verified);
    internal void Improved() => Interlocked.Increment(ref _improved);
    internal void SaveLaneSummary(string summary) => Volatile.Write(ref _laneSummary, summary);
    internal WorkerSnapshot Snapshot()
    {
        var perLane = new long[_laneWork.Length];
        for (int i = 0; i < perLane.Length; i++) perLane[i] = Interlocked.Read(ref _laneWork[i]);
        lock (_gate) return new(Id, Kind, Volatile.Read(ref _lanes), Volatile.Read(ref _lastLane) * 1000d / Stopwatch.Frequency,
            perLane.Sum(), Volatile.Read(ref _verified), Volatile.Read(ref _improved), _workers.Select(x => x.Read()).ToArray(), perLane)
            { LaneSummary = Volatile.Read(ref _laneSummary) };
    }
}
