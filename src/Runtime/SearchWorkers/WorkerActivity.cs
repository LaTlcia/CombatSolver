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
    internal int ProcessId => Volatile.Read(ref _processId);

    internal void ProcessStarted(int processId)
    {
        Volatile.Write(ref _processId, processId);
        Advance(WorkerStage.ProcessStarted);
    }

    internal void WarmDispatched() => Interlocked.Exchange(ref _warmDispatch, Stopwatch.GetTimestamp() - _origin);
    private sealed record Counters(long Nodes, long Transitions, int Reports, bool Final, long AllocatedBytes);
    private Counters _counters = new(0, 0, 0, false, 0);
    // The pipe may still drain after the portfolio returns. Diagnostics and
    // the result must use the same cutoff, without suppressing protocol checks.
    private WorkerSample? _closed;
    internal WorkerSample Accounting => Volatile.Read(ref _closed) ?? Read();
    internal WorkerSample CloseAccounting()
    {
        var sample = Read();
        return Interlocked.CompareExchange(ref _closed, sample, null) ?? sample;
    }
    // Same cumulative receipt as Read(), without formatting a diagnostic sample per heartbeat.
    internal long ReportedNodes => Volatile.Read(ref _counters).Nodes;
    private sealed record Assignment(WorkerTactic Tactic, int Seed, OpeningFamily? Family, int Turn);
    private Assignment? _assignment;
    private int _accepted;
    private string? _failure;

    internal void Assign(WorkerRequest request) =>
        Volatile.Write(ref _assignment, new(request.Tactic, request.Seed, request.TacticalSeed?.Family, request.PrefixTurn));

    internal void AcceptPrefix()
    {
        if (_assignment is not { Turn: > 1 } || Volatile.Read(ref _stage) != (int)WorkerStage.SearchStarted ||
            Interlocked.Exchange(ref _accepted, 1) != 0)
            throw new InvalidDataException("Unexpected tactical acknowledgement.");
    }

    internal void Advance(WorkerStage stage)
    {
        int index = (int)stage;
        if (Volatile.Read(ref _stage) != index - 1) return;
        _times[index] = Stopwatch.GetTimestamp() - _origin;
        Volatile.Write(ref _stage, index);
    }

    internal void Fail(string reason) => Interlocked.CompareExchange(ref _failure, reason, null);
    // The pipe has a single reader. Publish one immutable cumulative sample, never
    // add overlapping PROGRESS frames or turn a cancelled sample into a refund.
    internal void Report(long nodes, long transitions, bool final, long allocatedBytes = 0)
    {
        var previous = _counters;
        if (previous.Final || nodes < previous.Nodes || transitions < previous.Transitions)
            throw new InvalidDataException("Non-monotonic worker counters.");
        Volatile.Write(ref _counters, new(nodes, transitions, previous.Reports + (final ? 0 : 1), final, allocatedBytes));
    }
    internal void Contributed() => Volatile.Write(ref _improved, 1);
    internal WorkerSample Read()
    {
        int stage = Volatile.Read(ref _stage);
        var work = Volatile.Read(ref _counters);
        var assignment = Volatile.Read(ref _assignment);
        long warm = Interlocked.Read(ref _warmDispatch);
        double Ms(int i) => i > stage ? 0 : _times[i] * 1000d / Stopwatch.Frequency;
        return new((WorkerStage)stage, Ms(1), Ms(2), Ms(3), Ms(4), Ms(5),
            work.Transitions, Volatile.Read(ref _improved) != 0, Volatile.Read(ref _failure),
            warm > 0, warm * 1000d / Stopwatch.Frequency, Volatile.Read(ref _processId),
            work.Nodes, work.Reports, work.Final)
        {
            Tactic = assignment?.Tactic.ToString(), Seed = assignment?.Seed ?? 0,
            PrefixFamily = assignment?.Family?.ToString(), PrefixTurn = assignment?.Turn ?? 0,
            PrefixAccepted = Volatile.Read(ref _accepted) != 0, AllocatedBytes = work.AllocatedBytes
        };
    }
}

internal sealed record WorkerSample(WorkerStage Stage, double AdmittedMs, double ProcessStartedMs,
    double RootRestoredMs, double SearchStartedMs, double CompletedMs, long Transitions, bool Improved, string? Failure,
    bool WarmReused, double WarmDispatchMs, int ProcessId, long Nodes, int ProgressReports, bool Final)
{
    public string? Tactic { get; init; }
    public int Seed { get; init; }
    public string? PrefixFamily { get; init; }
    public int PrefixTurn { get; init; }
    public bool PrefixAccepted { get; init; }
    public long AllocatedBytes { get; init; }
}

internal sealed record PrimaryLaneSample(long Nodes, long Transitions, double ElapsedMs, string Stop);

internal sealed record WorkerSnapshot(long Id, string Kind, int LaneCount, double StartupMs, long LaneTransitions, int Verified,
    int LaneImprovements, WorkerSample[] Children, long[] PerLane)
{
    internal string? LaneSummary { get; init; }
    internal PrimaryLaneSample? Primary { get; init; }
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
        (Primary is { } p ? $"primaryNodes={p.Nodes} primaryMs={p.ElapsedMs:F2} primaryStop={p.Stop} " : "") +
        $"requestedWorkers={Requested} admitted={Admitted} processStarted={ProcessStarted} rootRestored={RootRestored} searchStarted={SearchStarted} completed={Completed} " +
        $"warmReused={WarmReused} warmDispatchMs={WarmDispatchMs:F2} workerTransitions={Transitions} workerImprovements={Improvements} stages_ms=[{string.Join(" | ", Children.Select(c =>
            $"pid={c.ProcessId} warmDispatchMs={c.WarmDispatchMs:F2} {c.AdmittedMs:F1}/{c.ProcessStartedMs:F1}/{c.RootRestoredMs:F1}/{c.SearchStartedMs:F1}/{c.CompletedMs:F1} {c.Stage} " +
            (c.Tactic == null ? "" : $"tactic={c.Tactic} seed={c.Seed} prefix={c.PrefixFamily ?? "none"}:{c.PrefixTurn} accepted={c.PrefixAccepted} allocatedBytes={c.AllocatedBytes} ") +
            $"counts={(c.Final ? "final" : c.Stage >= WorkerStage.SearchStarted ? "partial" : "none")} nodes={c.Nodes} transitions={c.Transitions} reports={c.ProgressReports} {c.Failure}"))}]" +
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
    private PrimaryLaneSample? _primary;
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
    internal bool FinishPrimary(SearchRequestWorkSnapshot work, string reason) =>
        Interlocked.CompareExchange(ref _primary, new PrimaryLaneSample(work.ExpandedNodes, work.TransitionCount,
            work.Elapsed.TotalMilliseconds, reason), null) == null;
    internal void Verified() => Interlocked.Increment(ref _verified);
    internal void Improved() => Interlocked.Increment(ref _improved);
    internal void SaveLaneSummary(string summary) => Volatile.Write(ref _laneSummary, summary);
    internal WorkerSnapshot Snapshot()
    {
        var perLane = new long[_laneWork.Length];
        for (int i = 0; i < perLane.Length; i++) perLane[i] = Interlocked.Read(ref _laneWork[i]);
        var primary = Volatile.Read(ref _primary);
        if (primary != null) perLane[0] = primary.Transitions;
        lock (_gate) return new(Id, Kind, Volatile.Read(ref _lanes), Volatile.Read(ref _lastLane) * 1000d / Stopwatch.Frequency,
            perLane.Sum(), Volatile.Read(ref _verified), Volatile.Read(ref _improved), _workers.Select(x => x.Accounting).ToArray(), perLane)
            { LaneSummary = Volatile.Read(ref _laneSummary), Primary = primary };
    }
}
