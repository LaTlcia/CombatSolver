using System.Diagnostics;
using CombatSolver.Engine.Common;

namespace CombatSolver;

internal static partial class WorkerPortfolio
{
    internal sealed class LocalLane(SearchLaneBudget.Lane quota)
    {
        private SolverResult? _latest;
        internal SearchLaneBudget.Lane Quota { get; } = quota;
        internal readonly SearchRequestWorkTotals Work = new();
        internal long Expanded, Transitions;
        internal Task Completion = Task.CompletedTask;
        internal void Offer(SolverResult result) => Interlocked.Exchange(ref _latest, result);
        internal SolverResult? Take() => Interlocked.Exchange(ref _latest, null);
    }

    // Keep the primary thread as the sole publisher, including after its own
    // ILS loop finishes. Takeover cancellation is signalled directly by the UI.
    internal static void WaitForLocalLanes(Task completion, CancellationToken cancellation, Action drain)
    {
        Task[] pending = [completion];
        while (!completion.IsCompleted && !cancellation.IsCancellationRequested)
        {
            drain();
            Task.WaitAny(pending, 8);
        }
        completion.GetAwaiter().GetResult();
        if (!cancellation.IsCancellationRequested) drain();
    }

    // The foreground slot is already held. Admission is nonblocking and happens before
    // lane zero starts its clock. A helper can never debit a node from its reserved share.
    internal static SolverResult SolveAllocated(Task<WorkerRequest?> capture, int childCount,
        CombatRootSnapshot root, SolverDisplayNames names, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, CancellationToken token, Action<SolverProgress>? progress,
        SearchGcScope gc, bool refining = false, WorkerActivity? request = null)
    {
        var activity = request ?? new WorkerActivity(refining ? "refine" : "solo");
        var seeds = policy.IlsSeeds ?? new SearchSeedSequence(policy.Ils!.Seed);
        policy = policy with { Ils = policy.Ils! with { Seed = seeds.Reserve() }, IlsSeedCount = SearchSeedSequence.BlockSize };
        int nodes = policy.Profile.MaxExpandedNodes;
        int timeMs = policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds;
        int helpers = !Entry.IsPreCombatWorker && root.SupportsLocalLanes && !policy.VerifyIncrementalSearch &&
            !policy.MeasurePhasePerformance && policy.DevelopmentStrategy == null && timeMs > 0
            ? Math.Min(Math.Min(3, childCount), Math.Max(0, nodes / 128)) : 0;
        // At least half the request belongs to the primary until it finishes. A
        // delayed child can only take quota from the other half, never from lane zero.
        int primaryReserve = nodes - nodes / 2;
        int auxiliarySlots = childCount > helpers && CanStartWorkers(timeMs) ? childCount : helpers;
        int share = Math.Max(1, nodes / 2 / Math.Max(1, auxiliarySlots));
        var started = Stopwatch.GetTimestamp();
        using var isolation = SimulationNotificationIsolation.Enter(root.SupportsLocalLanes);
        var primaryClones = NativeModelCloneConcurrency.SnapshotCounts();
        long independentClones = 0, lockedClones = 0;
        var takeover = policy.Interaction?.TakeoverToken ?? default;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, takeover);
        var permits = new Queue<SearchWorkLease>();
        var coordinator = new PortfolioProgress(root, policy, stop, takeover, progress, started);
        var lanes = coordinator.Local;
        SearchLaneBudget? budget = null;
        var frontier = new Lock();
        WinCost? verifiedBest = null, verifiedPrimary = null;
        activity.EnterLane();
        try
        {
            for (int i = 1; i <= helpers; ++i)
            {
                var cpu = SearchWorkScheduler.TryAcquire(SearchWorkKind.RefineCurrentCombat, stop.Token);
                if (cpu == null) break;
                permits.Enqueue(cpu);
            }
            if (permits.Count != 0)
                budget = new(nodes, permits.Count + 1, nodes - permits.Count * share, solo: true);
            while (permits.TryPeek(out var permit))
            {
                int i = lanes.Count + 1;
                var lane = new LocalLane(budget![i]);
                var role = (IlsRole)i;
                int seed = seeds.Reserve();
                var participant = gc.Join();
                try
                {
                    var frozen = root.ForkForLane();
                    var lease = permit;
                    lane.Completion = Task.Factory.StartNew(() =>
                    {
                        using (lease)
                        using (participant)
                        using (SimulationNotificationIsolation.Enter(frozenLane: true))
                        {
                            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                            var clones = NativeModelCloneConcurrency.SnapshotCounts();
                            string? stopReason = "fault";
                            try
                            {
                                Search(lane, frozen, role, seed, lease.Token);
                                stopReason = null;
                            }
                            catch (OperationCanceledException) when (lease.Token.IsCancellationRequested)
                            {
                                stopReason = takeover.IsCancellationRequested ? "takeover" : token.IsCancellationRequested
                                    ? "cancelled" : stop.IsCancellationRequested ? "portfolio_stop" : "preempted";
                            }
                            finally
                            {
                                RecordClones(clones);
                                var totals = lane.Work.Snapshot();
                                Volatile.Write(ref lane.Expanded, totals.ExpandedNodes);
                                lane.Transitions = totals.TransitionCount;
                                activity.AddTransitions(lane.Transitions, (int)role);
                                lane.Quota.Finish(checked((int)lane.Expanded), stopReason);
                            }
                        }
                    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    permits.Dequeue();
                    lanes.Add(lane);
                }
                catch
                {
                    participant.Dispose();
                    throw;
                }
            }

            var main = lanes.Count == 0 ? policy : policy with
            {
                LocalLane = budget![0],
                MaxDegreeOfParallelism = 1
            };
            var work = SolveWithWorkers(capture, childCount - lanes.Count, primaryReserve, root, names, damage, main,
                token, coordinator, refining, seeds, activity, childCount == 0 ? null : RewardPrimary, AdvanceFrontier);
            if (lanes.Count == 0 && coordinator.Children.Count == 0) return work;
            if (work.ProvedIlsOptimum || WinCost.PolicyOptimal(work.CompleteVictoryCost) ||
                policy.Interaction?.CurrentTakeoverRequest != null) stop.Cancel();
            if (lanes.Count != 0)
            {
                WaitForLocalLanes(Task.WhenAll(lanes.Select(l => l.Completion)), stop.Token, coordinator.Tick);
                // Include any already verified result that raced the internal stop.
                if (!takeover.IsCancellationRequested && !token.IsCancellationRequested) coordinator.DrainLocal(coordinator.Now);
            }
            token.ThrowIfCancellationRequested();
            var best = coordinator.Best;
            var selected = work;
            if (work.ResultScope != SolverResultScope.RouteAdoption &&
                policy.Interaction?.CurrentTakeoverRequest is { Kind: SearchTakeoverKind.AdoptRoute, RouteAdoptionSeed: { } pinned })
                selected = pinned.Materialize().ForNewRequest(SolverResultScope.RouteAdoption, work);
            else if (work.ResultScope == SolverResultScope.SearchCompletion && !takeover.IsCancellationRequested &&
                best?.CompleteVictoryCost is { } alternative &&
                (work.CompleteVictoryCost is not { } local || alternative.CompareTo(local) < 0))
            {
                selected = best.ForNewRequest(work.ResultScope, work);
                if (coordinator.LocalLed) activity.Improved();
            }
            selected = selected.MergeHopperEvidence(work).MergeHopperEvidence(best);
            selected.TotalExpandedNodes = work.TotalExpandedNodes + lanes.Sum(l => l.Expanded);
            if (selected.TotalExpandedNodes + work.UnreportedWorkerNodeQuota > nodes)
                throw new InvalidOperationException("Local and process search exceeded their shared node budget.");
            selected.TotalTransitionCount = work.TotalTransitionCount + lanes.Sum(l => l.Transitions);
            selected.TotalWorkerAllocatedBytes = work.TotalWorkerAllocatedBytes + lanes.Sum(l => l.Work.Snapshot().WorkerAllocatedBytes);
            selected.SingleSessionSearch = false;
            selected.TotalSearchElapsed = Stopwatch.GetElapsedTime(started);
            selected.RequestBudget = new(selected.TotalExpandedNodes, nodes, (long)selected.TotalSearchElapsed.TotalMilliseconds, timeMs);
            return selected;
        }
        finally
        {
            stop.Cancel();
            while (permits.TryDequeue(out var pending)) pending.Dispose();
            try { if (lanes.Any(l => !l.Completion.IsCompleted)) Task.WhenAll(lanes.Select(l => l.Completion)).GetAwaiter().GetResult(); }
            finally
            {
                if (budget != null)
                {
                    RecordClones(primaryClones);
                    activity.SaveLaneSummary($"{budget} independent_clone_count={independentClones} locked_clone_count={lockedClones}");
                }
                policy.Diagnostics.Info($"[CombatSolver/Workers] {activity.Snapshot()}");
            }
        }

        // One reduction per completed lane. Cloning itself only touches thread-local counters.
        void RecordClones((long Independent, long Locked) start)
        {
            var end = NativeModelCloneConcurrency.SnapshotCounts();
            Interlocked.Add(ref independentClones, end.Independent - start.Independent);
            Interlocked.Add(ref lockedClones, end.Locked - start.Locked);
        }

        bool AdvanceFrontier(WinCost cost)
        {
            lock (frontier)
            {
                if (verifiedBest is { } bestCost && cost.CompareTo(bestCost) >= 0) return false;
                verifiedBest = cost;
                return true;
            }
        }

        void RewardPrimary(WinCost cost)
        {
            if (verifiedPrimary is { } previous && cost.CompareTo(previous) >= 0) return;
            verifiedPrimary = cost;
            bool advanced = AdvanceFrontier(cost);
            budget?[0].Improved(advanced);
        }

        void Search(LocalLane lane, CombatRootSnapshot frozen, IlsRole role, int seed, CancellationToken cancellation)
        {
            activity.EnterLane();
            var options = policy.Ils! with { Seed = seed, Role = role };
            var independent = policy with
            {
                LocalLane = lane.Quota, MaxDegreeOfParallelism = 1,
                Ils = options, IlsSeeds = null, Interaction = null, VictoryExits = null,
                MemoryPressureSignal = new(), RequestWorkTotals = null, ReplayWork = null, PrimaryIncumbents = null,
                PortfolioTelemetry = null, Diagnostics = new(static _ => { }, static _ => { }),
                PrimaryIlsNodeLimit = HelperLimit,
                RouteAdoptionCancellationToken = cancellation
            };
            int HelperLimit()
            {
                // Lane zero alone owns reclaim and restart. Do not permanently retire
                // helpers when GC merely crosses a transient checkpoint.
                var signal = policy.MemoryPressureSignal;
                if (!signal.IsEnabled || !signal.IsLimitReached()) return nodes;
                while (signal.IsEnabled && signal.IsLimitReached())
                {
                    if (coordinator.PrimaryFinished || Stopwatch.GetElapsedTime(started).TotalMilliseconds >= timeMs)
                        return 0;
                    if (cancellation.WaitHandle.WaitOne(1)) cancellation.ThrowIfCancellationRequested();
                }
                return nodes;
            }
            SolverResult? published = null;
            void Verify(SolverResult result)
            {
                if (result.CompleteVictoryCost is not { } cost || published?.CompleteVictoryCost is { } old &&
                    cost.CompareTo(old) >= 0 && !SolverResult.ImprovesHopperLoss(result.HopperRecoveryLoss, published.HopperRecoveryLoss)
                    && !SolverResult.ImprovesHopperLoss(result.HopperEscapeLoss, published.HopperEscapeLoss)) return;
                cancellation.ThrowIfCancellationRequested();
                var verified = VerifyVictory(frozen, names, damage, independent, result, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (policy.IncludeTurnSetup) policy.VictoryExits?.KeepOpening(verified);
                activity.Verified();
                published = published == null ? verified : SolverResult.SelectVictory(verified, published);
                lane.Quota.Improved(AdvanceFrontier(cost));
                lane.Offer(published);
            }
            var final = CombatSearchCoordinator.Solve(frozen, names, damage, independent, cancellation, update =>
            {
                // Work.Record runs in Solve's finally. Until then publish the live,
                // cumulative expansion count even when there is no new victory.
                Volatile.Write(ref lane.Expanded, update.ExpandedNodes);
                if (update.CompleteVictoryCost is { } cost && update.RouteAdoptionSeed is { } candidate &&
                    (published?.CompleteVictoryCost is not { } previous || cost.CompareTo(previous) < 0
                     || update.ImprovesHopperEvidence(published))) Verify(candidate.Materialize());
            }, lane.Work);
            Verify(final);
        }
    }
}
