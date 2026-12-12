using System.Diagnostics;

namespace CombatSolver;

internal static partial class WorkerPortfolio
{
    private sealed class LocalLane(SearchLaneBudget.Lane quota)
    {
        private SolverResult? _latest;
        internal SearchLaneBudget.Lane Quota { get; } = quota;
        internal readonly SearchRequestWorkTotals Work = new();
        internal long Expanded, Transitions;
        internal Task Completion = Task.CompletedTask;
        internal void Offer(SolverResult result) => Interlocked.Exchange(ref _latest, result);
        internal SolverResult? Take() => Interlocked.Exchange(ref _latest, null);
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
        int auxiliarySlots = timeMs > MinimumWorkerWindowMs ? childCount : helpers;
        int share = Math.Max(1, nodes / 2 / Math.Max(1, auxiliarySlots));
        var started = Stopwatch.GetTimestamp();
        using var isolation = SimulationNotificationIsolation.Enter(root.SupportsLocalLanes);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var permits = new Queue<SearchWorkLease>();
        List<LocalLane> lanes = [];
        SearchLaneBudget? budget = null;
        var frontier = new Lock();
        WinCost? verifiedBest = null;
        activity.EnterLane();
        int primaryFinished = 0;
        SolverResult? best = null;
        int version = -100_000;
        SolverResult? displayed = null;
        SolverRouteAdoptionSeed? adoption = null;
        try
        {
            for (int i = 1; i <= helpers; ++i)
            {
                var cpu = SearchWorkScheduler.TryAcquire(SearchWorkKind.RefineCurrentCombat, stop.Token);
                if (cpu == null) break;
                permits.Enqueue(cpu);
            }
            if (permits.Count != 0)
                budget = new(nodes, permits.Count + 1, nodes - permits.Count * share);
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
                            try { Search(lane, frozen, role, seed, lease.Token); }
                            catch (OperationCanceledException) when (lease.Token.IsCancellationRequested) { }
                            finally
                            {
                                var totals = lane.Work.Snapshot();
                                lane.Expanded = totals.ExpandedNodes;
                                lane.Transitions = totals.TransitionCount;
                                activity.AddTransitions(lane.Transitions, (int)role);
                                lane.Quota.Finish(checked((int)lane.Expanded));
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
                token, lanes.Count == 0 ? progress : Publish, refining, seeds, activity);
            Volatile.Write(ref primaryFinished, 1);
            if (lanes.Count == 0) return work;
            budget![0].Finish(checked((int)(work.TotalExpandedNodes + work.UnreportedWorkerNodeQuota)));
            if (work.ProvedIlsOptimum || WinCost.PolicyOptimal(work.CompleteVictoryCost) ||
                policy.Interaction?.CurrentTakeoverRequest != null) stop.Cancel();
            Task.WhenAll(lanes.Select(l => l.Completion)).GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            Drain();
            var selected = work;
            if (work.ResultScope == SolverResultScope.SearchCompletion && policy.Interaction?.CurrentTakeoverRequest == null &&
                best?.CompleteVictoryCost is { } alternative &&
                (work.CompleteVictoryCost is not { } local || alternative.CompareTo(local) < 0))
            {
                selected = best.ForNewRequest(work.ResultScope, work);
                activity.Improved();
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
            finally { policy.Diagnostics.Info($"[CombatSolver/Workers] {activity.Snapshot()} {budget}"); }
        }

        void Reward(SearchLaneBudget.Lane lane, WinCost cost)
        {
            lock (frontier)
            {
                if (verifiedBest is { } bestCost && cost.CompareTo(bestCost) >= 0) return;
                verifiedBest = cost;
                lane.Improved();
            }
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
                    if (Volatile.Read(ref primaryFinished) != 0 || Stopwatch.GetElapsedTime(started).TotalMilliseconds >= timeMs)
                        return 0;
                    if (cancellation.WaitHandle.WaitOne(1)) cancellation.ThrowIfCancellationRequested();
                }
                return nodes;
            }
            WinCost? published = null;
            void Verify(SolverResult result)
            {
                if (result.CompleteVictoryCost is not { } cost || published is { } old && cost.CompareTo(old) >= 0) return;
                cancellation.ThrowIfCancellationRequested();
                var verified = VerifyVictory(frozen, names, damage, independent, result, cancellation);
                activity.Verified();
                published = cost;
                Reward(lane.Quota, cost);
                lane.Offer(verified);
            }
            var final = CombatSearchCoordinator.Solve(frozen, names, damage, independent, cancellation, update =>
            {
                if (update.CompleteVictoryCost is { } cost && update.RouteAdoptionSeed is { } candidate &&
                    (published == null || cost.CompareTo(published.Value) < 0)) Verify(candidate.Materialize());
            }, lane.Work);
            Verify(final);
        }

        void Drain()
        {
            foreach (var lane in lanes)
            {
                if (lane.Completion.IsFaulted) lane.Completion.GetAwaiter().GetResult();
                if (lane.Take() is not { } candidate) continue;
                best = best == null ? candidate : SolverResult.SelectVictory(candidate, best);
            }
        }

        void Publish(SolverProgress update)
        {
            Drain();
            if (update.CompleteVictoryCost is { } mainCost &&
                update.RouteAdoptionSeed is { CandidateVersion: > 0 } mainSeed)
            {
                // Materialization replays from a fresh simulator and checks the final state key.
                _ = mainSeed.Materialize();
                Reward(budget![0], mainCost);
            }
            if (progress == null) return;
            if (best is { CompleteVictoryCost: { } cost } verified &&
                (update.CompleteVictoryCost is not { } primary || cost.CompareTo(primary) < 0))
            {
                if (!ReferenceEquals(displayed, verified))
                {
                    displayed = verified;
                    adoption = new(--version, verified.BestNode.Actions, () => verified.ForNewRequest(SolverResultScope.RouteAdoption));
                }
                int id = version;
                update = update with
                {
                    CurrentBestResult = CombatSearchCoordinator.CapturePortfolioQuality(root, policy, verified),
                    CurrentTurnPreview = SolverCurrentTurnPreview.FromResult(verified, id),
                    SpeculativeRoutePreview = SolverSpeculativeRoutePreview.FromResult(verified, id),
                    RouteAdoptionSeed = adoption
                };
            }
            progress(update with { MaxNodes = nodes });
        }
    }
}
