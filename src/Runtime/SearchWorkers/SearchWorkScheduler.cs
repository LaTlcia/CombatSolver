namespace CombatSolver;

internal enum BackgroundSearchMode { Off, RemainingBudget, WhileStateUnchanged }
internal enum SearchWorkKind { ForegroundCombat, RefineCurrentCombat, PreviewNextCombat }

internal sealed class SearchWorkLease(SearchWorkKind kind, CancellationToken owner) : IDisposable
{
    private readonly CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(owner);
    internal SearchWorkKind Kind { get; } = kind;
    internal bool Retiring { get; private set; }
    internal CancellationToken Token => cancellation.Token;

    internal void Retire()
    {
        if (Retiring) return;
        Retiring = true;
        _ = cancellation.CancelAsync();
    }

    public void Dispose()
    {
        if (SearchWorkScheduler.Release(this)) cancellation.Dispose();
    }
}

internal static class SearchWorkScheduler
{
    private sealed record Waiter(SearchWorkKind Kind, CancellationToken Token);
    private static readonly object Gate = new();
    private static readonly List<SearchWorkLease> Active = [];
    internal static int ActiveLanes { get { lock (Gate) return Active.Count; } }
    private static readonly List<Waiter> Waiting = [];
    private static TaskCompletionSource _changed = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static async Task<SearchWorkLease> AcquireAsync(SearchWorkKind kind, CancellationToken token)
    {
        var waiter = new Waiter(kind, token);
        lock (Gate) { Waiting.Add(waiter); Update(); }
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task next;
                lock (Gate)
                {
                    var first = Waiting.FirstOrDefault(w => w.Kind == SearchWorkKind.ForegroundCombat) ?? Waiting.FirstOrDefault();
                    if (ReferenceEquals(first, waiter) && Active.Count < SolverSettings.SearchThreadLimit)
                    {
                        Waiting.RemoveAt(Waiting.FindIndex(w => ReferenceEquals(w, waiter)));
                        var lease = new SearchWorkLease(kind, token);
                        Active.Add(lease);
                        Update();
                        return lease;
                    }
                    next = _changed.Task;
                }
                await next.WaitAsync(token).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (Gate)
            {
                if (Waiting.RemoveAll(w => ReferenceEquals(w, waiter)) != 0) Update();
            }
        }
    }

    internal static SearchWorkLease? TryAcquire(SearchWorkKind kind, CancellationToken token)
    {
        lock (Gate)
        {
            if (token.IsCancellationRequested || Waiting.Count != 0 || Active.Count >= SolverSettings.SearchThreadLimit)
                return null;
            var lease = new SearchWorkLease(kind, token);
            Active.Add(lease);
            return lease;
        }
    }

    internal static void SettingsChanged() { lock (Gate) Update(); }

    internal static bool Release(SearchWorkLease lease)
    {
        lock (Gate)
        {
            if (!Active.Remove(lease)) return false;
            Update();
            return true;
        }
    }

    private static void Update()
    {
        int inUse = Active.Count(l => !l.Retiring);
        int foregroundWaiting = Waiting.Count(w => w.Kind == SearchWorkKind.ForegroundCombat && !w.Token.IsCancellationRequested);
        int retire = inUse + foregroundWaiting - SolverSettings.SearchThreadLimit;
        // A cancelled lane retains its slot until the simulator or OS child actually exits.
        for (int index = Active.Count - 1; retire > 0 && index >= 0; index--)
        {
            var lane = Active[index];
            if (lane.Retiring || lane.Kind == SearchWorkKind.ForegroundCombat) continue;
            lane.Retire();
            retire--;
        }
        var previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }
}
