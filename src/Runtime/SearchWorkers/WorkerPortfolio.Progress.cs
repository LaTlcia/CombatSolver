using System.Diagnostics;

namespace CombatSolver;

internal static partial class WorkerPortfolio
{
    // One request, one publisher. Local lanes write only their mailbox and
    // cumulative counter. The pipe reader owns the equivalent worker receipt.
    internal sealed class PortfolioProgress(CombatRootSnapshot root, SearchPolicySnapshot policy,
        CancellationTokenSource stop, CancellationToken generation, Action<SolverProgress>? publish,
        long started)
    {
        private const int HeartbeatMs = 100;
        private readonly int _totalMs = policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds;
        private readonly int _nodes = policy.Profile.MaxExpandedNodes;
        internal readonly List<LocalLane> Local = [];
        internal readonly List<WorkerTrace> Children = [];
        private SolverProgress _frame = new(root.StartTurnNumber, root.StartTurnNumber,
            0, 0, 0, 0, policy.Profile.MaxExpandedNodes, 0, 0, 0, "正在搜索");
        private SolverResult? _verified;
        private readonly ThinkingWindow _window = policy.ForegroundWindow ??
            new(policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds, policy.QuickThinking);
        private readonly long _offset = policy.ForegroundWindow is { } request
            ? Math.Max(0, (long)Stopwatch.GetElapsedTime(request.Started, started).TotalMilliseconds) : 0;
        private long _primaryNodes, _lastProgressMs = -HeartbeatMs;
        private long? _closedChildNodes;
        private int _lastReviewed;
        private int _version = -1; // -1 reserved for a cached plan, positive IDs for the primary.
        private volatile bool _primaryFinished;
        private bool _changed;
        internal bool NeedsUpdates => publish != null || Local.Count != 0;
        internal void SealChildren(long nodes) => _closedChildNodes = nodes;
        internal bool PrimaryFinished => _primaryFinished;
        internal bool LocalLed { get; private set; }
        internal SolverResult? Best => _verified;
        internal long Now => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        internal CancellationToken Token => stop.Token;

        // Preserve the full improvement window for short and medium requests.
        internal static int PatienceMs(int totalMs, bool quick = true) =>
            ThinkingWindow.PatienceMs(totalMs, quick);

        internal void Primary(SolverProgress update)
        {
            if (stop.IsCancellationRequested) return;
            _primaryNodes = update.ExpandedNodes;
            _frame = SearchInteractionState.RetainVictory(_frame, update);
            long now = Now;
            DrainLocal(now);
            Send(now); // primary callback already throttles ordinary updates and forces new wins
        }

        internal void EndPrimary(long nodes, SolverResult? victory, long now)
        {
            _primaryNodes = nodes;
            _primaryFinished = true;
            _window.FinishPrimary(_offset + now);
            if (victory != null) Offer(victory, now);
        }

        // Only final primary results and independently replayed auxiliary routes
        // enter the patience ledger. A cached UI preview cannot start the timer.
        internal void Offer(SolverResult route, long now, bool local = false)
        {
            if (route.CompleteVictoryCost is not { } cost) return;
            var previous = _verified;
            var selected = previous == null ? route : SolverResult.SelectVictory(route, previous);
            if (ReferenceEquals(previous, selected)) return;
            if (previous?.CompleteVictoryCost is not { } old || cost.CompareTo(old) < 0)
                LocalLed = local;
            _verified = selected;
            _window.Improved(_offset + now); // strict WinCost improvement or new/better Hopper evidence
            if (publish == null || stop.IsCancellationRequested) return;
            var frame = _frame;
            if (frame.CompleteVictoryCost is { } shown && shown.CompareTo(selected.CompleteVictoryCost!.Value) <= 0 &&
                !SolverResult.ImprovesHopperLoss(selected.HopperRecoveryLoss, frame.SpeculativeRoutePreview?.HopperRecoveryLoss) &&
                !SolverResult.ImprovesHopperLoss(selected.HopperEscapeLoss, frame.SpeculativeRoutePreview?.HopperEscapeLoss)) return;
            int version = --_version;
            _frame = SearchInteractionState.RetainVictory(frame, frame with
            {
                CurrentBestResult = CombatSearchCoordinator.CapturePortfolioQuality(root, policy, selected),
                CurrentTurnPreview = SolverCurrentTurnPreview.FromResult(selected, version),
                SpeculativeRoutePreview = SolverSpeculativeRoutePreview.FromResult(selected, version),
                RouteAdoptionSeed = new(version, selected.BestNode.Actions, () => selected.ForNewRequest(SolverResultScope.RouteAdoption))
            });
            _changed = true;
        }

        internal void DrainLocal(long now)
        {
            foreach (var lane in Local)
            {
                if (lane.Completion.IsFaulted) lane.Completion.GetAwaiter().GetResult();
                if (lane.Take() is { } candidate) Offer(candidate, now, local: true);
            }
        }

        internal void Tick() => Tick(Now);

        internal void Tick(long now)
        {
            if (stop.IsCancellationRequested) return;
            DrainLocal(now);
            if (_changed || now - _lastProgressMs >= HeartbeatMs) Send(now);
            if (!_primaryFinished || _verified == null || stop.IsCancellationRequested) return;
            int patience = _window.Patience;
            if (WinCost.PolicyOptimal(_verified.CompleteVictoryCost)) stop.Cancel();
            else if (patience > 0 && _window.Remaining(_offset + now) == 0)
            {
                policy.Diagnostics.Info($"[CombatSolver/Workers] stop=post_primary_stall elapsed_ms={now} " +
                    $"patience_ms={patience} last_improvement_ms={_window.LastImprovement} cost={_verified.CompleteVictoryCost}");
                stop.Cancel();
            }
        }

        private void Send(long now)
        {
            if (publish == null || stop.IsCancellationRequested) return;
            long count = _primaryNodes;
            foreach (var lane in Local) count += Volatile.Read(ref lane.Expanded);
            if (_closedChildNodes is { } closed) count += closed;
            else foreach (var child in Children) count += child.ReportedNodes;
            int reviewed = (int)Math.Clamp(count, _lastReviewed, _nodes);
            _lastReviewed = reviewed;
            _lastProgressMs = Math.Max(_lastProgressMs, now);
            _changed = false;
            publish(_frame with
            {
                ExpandedNodes = reviewed, ReviewedWorldlines = reviewed, MaxNodes = _nodes,
                ElapsedMilliseconds = _lastProgressMs, RequestBudgetMilliseconds = _totalMs, Generation = generation
            });
        }
    }
}
