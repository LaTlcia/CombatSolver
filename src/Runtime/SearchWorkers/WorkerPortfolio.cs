using System.Diagnostics;

namespace CombatSolver;

internal static partial class WorkerPortfolio
{
    // Local A10 cold-start measurements include restoring the game model and the combat root.
    internal const int MinimumWorkerWindowMs = 3500;
    private const int WarmWindowMs = 600;

    // Rotate only at clean DONE boundaries, never from a partial receipt.
    internal static int TacticSlice(int remainingMs, bool searching, int round) =>
        searching && remainingMs >= 16_000 && round < 6
            ? Math.Clamp(remainingMs / 3, 7_000, 18_000) : remainingMs;

    private sealed class Assignment(IWorkerSession session, Mailbox mailbox, WorkerTrace trace,
        int quota, bool cycle, int round, bool rotate)
    {
        internal readonly IWorkerSession Session = session;
        internal readonly Mailbox Mailbox = mailbox;
        internal readonly WorkerTrace Trace = trace;
        internal readonly int Quota = quota, Round = round;
        internal readonly bool Cycle = cycle;
        internal bool Rotate = rotate;
        internal long Debit => !Rotate && Session.Completion.IsCompleted && Session.ExpandedNodes is { } spent
            ? Math.Clamp(spent, 0, Quota) : Quota;
    }

    private static bool CanStartWorkers(int remainingMs) => remainingMs > MinimumWorkerWindowMs ||
        remainingMs > WarmWindowMs && WarmWorkerPool.IdleCount > 0;

    internal static bool HasWorkerWindow(int remainingMs, long elapsedMs, bool primaryFinished,
        bool hasVictory, bool provedOptimal, bool refining, bool warm = false, bool tactical = false,
        bool seedReady = false)
    {
        if (remainingMs <= (warm ? WarmWindowMs : MinimumWorkerWindowMs) || provedOptimal) return false;
        // A provisional win does not exhaust the improvement budget. Prefer
        // the first settled prefix; never wait on a producer at the primary.
        if (tactical) return seedReady || primaryFinished || elapsedMs >= Math.Min(1000, (remainingMs + elapsedMs) / 4);
        if (hasVictory && !refining) return false;
        return elapsedMs >= 1000 || primaryFinished && !hasVictory;
    }

    // Revisit this choice on the next progress tick. No process, CPU lease or
    // node reservation is held on behalf of a not-yet-dispatched second worker.
    internal static bool AwaitDeeperSeed(int totalMs, int remainingMs, long waitedMs, bool warm,
        bool primaryFinished, int prefixTurn) => totalMs >= 5_000 && !primaryFinished && prefixTurn == 2 &&
        waitedMs < 1_000 && remainingMs > (warm ? WarmWindowMs : MinimumWorkerWindowMs) + 200;

    // Keep the first unchecked candidate and the latest improvement from each reader.
    // This bounds memory while preserving a valid first win if a subsequent packet is corrupt.
    private sealed class Mailbox
    {
        private byte[]? first;
        private byte[]? latest;

        internal void Offer(byte[] packet)
        {
            lock (this)
            {
                if (first == null) first = packet;
                else latest = packet;
            }
        }

        internal byte[]? Take()
        {
            lock (this)
            {
                var packet = first;
                first = latest;
                latest = null;
                return packet;
            }
        }
    }

    internal static SolverResult Solve(Task<WorkerRequest?> template, int childCount,
        CombatRootSnapshot root, SolverDisplayNames names, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, CancellationToken token, Action<SolverProgress>? progress, SearchGcScope gc)
    {
        using var lease = SearchWorkScheduler.AcquireAsync(SearchWorkKind.ForegroundCombat, token).GetAwaiter().GetResult();
        if (!Entry.IsPreCombatWorker && SolverSettings.Current.EnableNextBattlePreview && policy.Interaction is { } interaction &&
            NextBattleCoordinator.TryReplayPreview(root, names, damage, policy, lease.Token) is { } forecast)
        {
            interaction.OfferPreviousVictory(forecast, root, policy);
            if (interaction.Progress is { } update) progress?.Invoke(update);
        }
        if (policy.ForegroundWindow is { Quick: false } clock)
            policy = policy with { BudgetOverrideMilliseconds = Math.Max(1, clock.RemainingBudget(clock.ElapsedMs)) };
        return SolveAllocated(template, childCount, root, names, damage, policy, lease.Token, progress, gc);
    }

    private static SolverResult SolveWithWorkers(Task<WorkerRequest?> capture, int childCount, int primaryReserve,
        CombatRootSnapshot root, SolverDisplayNames names, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, CancellationToken token, PortfolioProgress coordinator, bool refining,
        SearchSeedSequence seeds, WorkerActivity activity, Action<WinCost>? primaryVictory,
        Func<WinCost, bool> advanceFrontier)
    {
        var auxiliaryToken = coordinator.Token;
        int totalMs = policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds;
        int totalNodes = policy.Profile.MaxExpandedNodes;
        long started = Stopwatch.GetTimestamp();
        long deadline = started + (long)Math.Ceiling(totalMs * (Stopwatch.Frequency / 1000d));
        TimeSpan Elapsed() => Stopwatch.GetElapsedTime(started);
        int Remaining() => (int)Math.Clamp(Math.Ceiling(Stopwatch.GetElapsedTime(
            Stopwatch.GetTimestamp(), deadline).TotalMilliseconds), 0, totalMs);
        int share = 0, primaryLimit = totalNodes;
        int dispatched = 0;
        long firstDispatchMs = 0;
        List<Assignment> lanes = [];
        var primaryWork = new SearchRequestWorkTotals();
        bool primaryReturned = false;
        long? childDebit = null;
        SolverResult? bestChild = null;
        try
        {
            if (Entry.IsPreCombatWorker || childCount <= 0 || totalNodes <= childCount || !CanStartWorkers(totalMs))
                return RunPrimary(policy, coordinator.NeedsUpdates ? PublishPrimary : null);

            var primaryPolicy = policy with { PrimaryIlsNodeLimit = () => ProvenOptimal(bestChild) ? 0 : primaryLimit };
            var work = RunPrimary(primaryPolicy, OnPrimaryProgress);
            if (work.ResultScope == SolverResultScope.SearchCompletion)
                AdmitChildren((int)Math.Min(totalNodes, work.TotalExpandedNodes), true,
                    work.CompleteVictoryCost.HasValue, ProvenOptimal(work));
            if (lanes.Count == 0) return work;

            // Drain all sources on the same thread, including local offers while a process runs.
            // A pinned UI selection owns its route, even if a newer member subsequently wins.
            while (!auxiliaryToken.IsCancellationRequested && Remaining() > 0
                && !ProvenOptimal(work) && !ProvenOptimal(bestChild))
            {
                token.ThrowIfCancellationRequested();
                DrainVictories();
                RotateChildren(work.CompleteVictoryCost.HasValue);
                if (lanes.All(lane => lane.Session.Completion.IsCompleted))
                {
                    DrainVictories(); // callbacks publish before Completion
                    coordinator.Tick();
                    break;
                }
                coordinator.Tick();
                auxiliaryToken.WaitHandle.WaitOne(Math.Min(25, Remaining()));
            }
            token.ThrowIfCancellationRequested();
            long primaryExpanded = work.TotalExpandedNodes;
            // Read each receipt once. Count partial work for the display, but
            // reserve the entire unreported balance until there is a DONE.
            long childExpanded = 0, childTransitions = 0, childBytes = 0, outstanding = 0;
            int pending = 0;
            foreach (var lane in lanes)
            {
                var sample = lane.Trace.CloseAccounting();
                childExpanded += sample.Nodes;
                if (!sample.Final)
                {
                    outstanding += lane.Quota - sample.Nodes;
                    pending++;
                }
                childTransitions += sample.Transitions;
                childBytes += sample.AllocatedBytes;
            }
            coordinator.SealChildren(childExpanded);
            childDebit = childExpanded + outstanding;
            long knownNodes = primaryExpanded + childExpanded;
            work.TotalTransitionCount += childTransitions;
            work.TotalWorkerAllocatedBytes += childBytes;
            work.UnreportedWorkerNodeQuota = outstanding;
            work.SingleSessionSearch = false;
            work.TotalExpandedNodes = knownNodes;
            work.TotalSearchElapsed = Elapsed();
            work.RequestBudget = new(knownNodes, totalNodes, (long)work.TotalSearchElapsed.TotalMilliseconds, totalMs);
            policy.Diagnostics.Info($"[CombatSolver/Workers] primary_nodes={primaryExpanded} child_node_quota={share} " +
                $"children={lanes.Count} reported_child_nodes={childExpanded} reported_child_transitions={childTransitions} " +
                $"children_without_final_count={pending}");
            return work;
        }
        finally
        {
            try
            {
                // The solver records these counters in its own finally, even if
                // cancellation unwinds before a SolverResult can be materialized.
                var totals = primaryWork.Snapshot();
                string reason = policy.Interaction?.TakeoverToken.IsCancellationRequested == true ? "takeover"
                    : token.IsCancellationRequested ? "cancelled" : !primaryReturned ? "fault"
                    : policy.LocalLane?.StopReason ?? "completed";
                if (activity.FinishPrimary(totals, reason) && policy.LocalLane is { } lane)
                {
                    childDebit ??= lanes.Sum(child => child.Session.ExpandedNodes ?? child.Quota);
                    lane.Finish(checked((int)(totals.ExpandedNodes + childDebit.Value)), reason);
                }
            }
            finally { foreach (var lane in lanes) lane.Session.Dispose(); }
        }

        bool ProvenOptimal(SolverResult? result) => result?.ProvedIlsOptimum == true || WinCost.PolicyOptimal(result?.CompleteVictoryCost);

        SolverResult RunPrimary(SearchPolicySnapshot options, Action<SolverProgress>? publish)
        {
            var result = CombatSearchCoordinator.Solve(root, names, damage, options, token, publish, primaryWork);
            primaryReturned = true;
            // Final selection replays the plan even when the progress throttle
            // suppressed its first victory. Credit it before merging OS workers.
            if (result.ResultScope == SolverResultScope.SearchCompletion && !auxiliaryToken.IsCancellationRequested)
            {
                var win = result.CompleteVictoryCost;
                coordinator.EndPrimary(result.TotalExpandedNodes, win.HasValue ? result : null, coordinator.Now);
                if (win is { } cost) primaryVictory?.Invoke(cost);
            }
            return result;
        }

        void PublishPrimary(SolverProgress update)
        {
            if (auxiliaryToken.IsCancellationRequested) return;
            if (primaryVictory != null && (policy.LocalLane != null || lanes.Count > 0) && update.CompleteVictoryCost.HasValue &&
                update.RouteAdoptionSeed is { CandidateVersion: > 0 } seed &&
                seed.Materialize().CompleteVictoryCost is { } cost)
                primaryVictory(cost);
            if (lanes.Count != 0 && !WinCost.PolicyOptimal(update.CompleteVictoryCost)) DrainVictories();
            coordinator.Primary(update);
        }

        void AdmitChildren(int consumed, bool primaryFinished, bool hasVictory, bool provedOptimal)
        {
            if (dispatched >= childCount || auxiliaryToken.IsCancellationRequested) return;
            if (!capture.IsCompletedSuccessfully || capture.Result is not { } template ||
                template.RootState != root.ContinuationStamp.StateText ||
                template.IncludeTurnSetup != policy.IncludeTurnSetup) return;
            int remaining = Remaining();
            bool warmOnly = remaining <= MinimumWorkerWindowMs;
            if (warmOnly && !CanStartWorkers(remaining)) return;
            var pool = root.StartTurnNumber == 1 && !policy.IncludeTurnSetup ? policy.LocalLane?.OpeningPool : null;
            // A pending prompt is already a complete worker root. No settled
            // prefix producer exists to wait for until that choice is made.
            bool ready = pool?.Peek(OpeningFamily.Cycle) != null ||
                         policy.IncludeTurnSetup && WarmWorkerPool.IdleCount > 0;
            if (!HasWorkerWindow(remaining, (long)Elapsed().TotalMilliseconds, primaryFinished, hasVictory, provedOptimal,
                    refining, warmOnly, policy.LocalLane != null, ready)) return;
            if (dispatched == 0)
            {
                int unspent = totalNodes - consumed;
                share = (primaryFinished ? unspent : Math.Min(unspent, totalNodes - primaryReserve)) / childCount;
                if (policy.LocalLane is { } lane)
                    share = Math.Min(share, (lane.Limit - Math.Max(consumed, primaryFinished ? 0 : primaryReserve)) / childCount);
                if (share <= 0) return;
                firstDispatchMs = (long)Elapsed().TotalMilliseconds;
            }
            int before = dispatched;
            while (dispatched < childCount && CanStartWorkers(Remaining()))
            {
                token.ThrowIfCancellationRequested();
                int i = dispatched + 1;
                bool cycle = (i & 1) != 0;
                var family = !cycle ? OpeningFamily.Tempo :
                    pool?.Extended == true ? OpeningFamily.Cycle : OpeningFamily.Engine;
                var prefix = i <= 2 ? pool?.Peek(family) : null;
                int window = Remaining();
                if (i == 2 && lanes.Count != 0 && pool?.CanPublishDeeper == true && prefix != null &&
                    AwaitDeeperSeed(totalMs, window, (long)Elapsed().TotalMilliseconds - firstDispatchMs,
                        WarmWorkerPool.IdleCount > 0, primaryFinished, prefix.Actions[^1].Turn + 1)) break;
                if (consumed + (long)share * (lanes.Count + 1) > (policy.LocalLane?.Limit ?? totalNodes)) break;
                // Native verification and previews share this scheduler. Leave
                // a delayed assignment pending until an actual CPU slot opens.
                var cpu = SearchWorkScheduler.TryAcquire(SearchWorkKind.RefineCurrentCombat, auxiliaryToken);
                if (cpu == null) break;
                try
                {
                    dispatched++;
                    int slice = TacticSlice(window, pool != null && coordinator.Best == null && !hasVictory, 0);
                    var request = template with { RequestId = Guid.NewGuid(), Seed = seeds.Reserve(), Nodes = share,
                        TimeMs = slice, DeadlineTimestamp = deadline, IlsSeedCount = SearchSeedSequence.BlockSize,
                        WarmOnly = window <= MinimumWorkerWindowMs,
                        AvoidProcessId = i == 2 && lanes.Count > 0 ? lanes[0].Trace.ProcessId : 0,
                        Tactic = cycle ? WorkerTactic.EngineCycle : WorkerTactic.TempoRescue,
                        TacticalSeed = prefix != null && WorkerRequest.CanTransfer(prefix) ? prefix : null };
                    var mailbox = new Mailbox();
                    var trace = activity.Request();
                    var reserved = cpu;
                    cpu = null;
                    if (WorkerProcess.StartReserved(request, reserved, mailbox.Offer, out var session, trace))
                    {
                        lanes.Add(new(session!, mailbox, trace, share, cycle, 0, slice < window));
                        coordinator.Children.Add(trace);
                    }
                }
                finally { cpu?.Dispose(); }
            }
            if (dispatched == before) return;
            // Debit only accepted workers. Both admission and the ILS limit check run on the primary thread.
            primaryLimit = totalNodes - share * lanes.Count;
            policy.Diagnostics.Info($"[CombatSolver/Workers] admission elapsed_ms={(long)Elapsed().TotalMilliseconds} " +
                $"primary_finished={primaryFinished} consumed_nodes={consumed} children={lanes.Count} child_node_quota={share}");
        }

        void OnPrimaryProgress(SolverProgress update)
        {
            AdmitChildren(update.ExpandedNodes, false, update.CompleteVictoryCost.HasValue, WinCost.PolicyOptimal(update.CompleteVictoryCost));
            PublishPrimary(update);
            if (lanes.Count == 0) return;
            RotateChildren(update.CompleteVictoryCost.HasValue);
            primaryLimit = totalNodes - (int)lanes.Sum(l => l.Debit);
        }

        void RotateChildren(bool hasVictory)
        {
            if (dispatched < childCount || policy.LocalLane?.OpeningPool is not { } pool ||
                capture is not { IsCompletedSuccessfully: true, Result: { } template }) return;
            for (int index = 0, end = lanes.Count; index < end; index++)
            {
                var old = lanes[index];
                if (!old.Rotate || !old.Session.Completion.IsCompleted || auxiliaryToken.IsCancellationRequested) continue;
                old.Rotate = false;
                int remaining = Remaining();
                var observed = old.Trace.Read();
                if (!observed.Final || observed.Failure != null || remaining <= WarmWindowMs ||
                    observed.Nodes >= old.Quota || WarmWorkerPool.IdleCount == 0) continue;
                bool searching = !hasVictory && coordinator.Best == null && bestChild == null;
                int round = old.Round + 1, quota = old.Quota - (int)observed.Nodes;
                bool cycle = !old.Cycle;
                int slice = TacticSlice(remaining, searching, round);
                var family = (OpeningFamily)((round + (cycle ? 0 : 2)) % 4);
                var cpu = SearchWorkScheduler.TryAcquire(SearchWorkKind.RefineCurrentCombat, auxiliaryToken);
                if (cpu == null) continue;
                try
                {
                    // The prior quota remains reserved until this handoff. The
                    // sum of DONE and the new hard cap is the original grant.
                    var prefix = pool.TakeRestart(round, family) ?? pool.Peek(family);
                    var request = template with
                    {
                        RequestId = Guid.NewGuid(), Seed = seeds.Reserve(), IlsSeedCount = SearchSeedSequence.BlockSize,
                        Nodes = quota, TimeMs = slice, DeadlineTimestamp = deadline, WarmOnly = true,
                        Tactic = cycle ? WorkerTactic.EngineCycle : WorkerTactic.TempoRescue,
                        TacticalSeed = prefix != null && WorkerRequest.CanTransfer(prefix) ? prefix : null
                    };
                    var mailbox = new Mailbox();
                    var trace = activity.Request();
                    var reserved = cpu;
                    cpu = null;
                    if (!WorkerProcess.StartReserved(request, reserved, mailbox.Offer, out var session, trace)) continue;
                    lanes.Add(new(session!, mailbox, trace, quota, cycle, round, slice < remaining));
                    coordinator.Children.Add(trace);
                    policy.Diagnostics.Info($"[CombatSolver/Workers] rotation={round} all_loss={searching} " +
                        $"tactic={request.Tactic} prefix={request.PrefixTurn} quota={quota} slice_ms={slice}");
                }
                finally { cpu?.Dispose(); }
            }
        }

        void DrainVictories()
        {
            // Check both buffered packets before testing the patience deadline.
            // A busy pipe must not monopolize the publisher with further offers.
            foreach (var lane in lanes)
            for (int i = 0; i < 2; ++i)
            {
                if (ProvenOptimal(bestChild) || Remaining() <= 0 || auxiliaryToken.IsCancellationRequested) return;
                var bytes = lane.Mailbox.Take();
                if (bytes == null) break;
                using var verification = CancellationTokenSource.CreateLinkedTokenSource(auxiliaryToken);
                verification.CancelAfter(Remaining());
                SolverResult checkedRoute;
                try
                {
                    checkedRoute = ReplayVictory(root, names, damage, policy, bytes, verification.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or AccessViolationException))
                {
                    // A malformed wire payload or invalid model action only disqualifies this candidate.
                    policy.Diagnostics.Info($"[CombatSolver/Workers] route_rejected error={ex.GetType().Name}");
                    continue;
                }
                // A replay can spend its last millisecond in a non-interruptible model call.
                token.ThrowIfCancellationRequested();
                if (ProvenOptimal(bestChild) || Remaining() <= 0 || auxiliaryToken.IsCancellationRequested) return;
                if (policy.IncludeTurnSetup) policy.VictoryExits?.KeepOpening(checkedRoute);
                if (bestChild != null)
                {
                    checkedRoute = SolverResult.SelectVictory(checkedRoute, bestChild);
                    if (ReferenceEquals(checkedRoute, bestChild)) continue;
                }
                activity.Verified();
                var workerCost = checkedRoute.CompleteVictoryCost!.Value;
                if (advanceFrontier(workerCost)) lane.Trace.Contributed();
                bestChild = checkedRoute;
                coordinator.Offer(checkedRoute, coordinator.Now);
                if (WinCost.PolicyOptimal(checkedRoute.CompleteVictoryCost))
                    policy.Diagnostics.Info($"[CombatSolver/Workers] stop=policy_optimal_reached cost={checkedRoute.CompleteVictoryCost}");
                policy.Diagnostics.Info($"[CombatSolver/Workers] verified_victory loss={checkedRoute.ProjectedBattleHpLost} turn={checkedRoute.CombatEndedTurn}");
            }
        }
    }

    internal static SolverResult ReplayVictory(CombatRootSnapshot root, SolverDisplayNames names,
        BattleDamageSnapshot damage, SearchPolicySnapshot policy, byte[] bytes, CancellationToken token)
    {
        return VerifyVictory(root, names, damage, policy, SolvedRouteCache.DeserializeRoute(bytes, root.Forecast), token);
    }

    internal static SolverResult VerifyVictory(CombatRootSnapshot root, SolverDisplayNames names,
        BattleDamageSnapshot damage, SearchPolicySnapshot policy, SolverResult proposal, CancellationToken token)
    {
        if (proposal.CompleteVictoryCost is not { } claimed || proposal.StartTurnNumber != root.StartTurnNumber
            || proposal.BestNode.ActionCount != proposal.BestNode.Actions.Count
            || (policy.IncludeTurnSetup ? proposal.TurnSetupPlayState == null
                : proposal.ComparisonRootState != root.ContinuationStamp.StateText || proposal.TurnSetupChoices.Count != 0)
            || proposal.BestNode.Actions.Any(a => !Enum.IsDefined(a.Kind)))
            throw new InvalidDataException("Worker victory has no matching combat root or action list.");

        SolverResult Replay(SolverResult witness)
        {
            if (witness.StartTurnNumber != root.StartTurnNumber || witness.HopperRecoveryHpAllowance != policy.HopperRecoveryHpAllowance
                || witness.CompleteVictoryCost is not { } cost ||
                witness.BestNode.ActionCount != witness.BestNode.Actions.Count)
                throw new InvalidDataException("Incomplete victory witness");
            return ReplayPlan(root, names, damage, policy, witness, witness.BestNode.Actions, cost, false, token);
        }
        var replayed = Replay(proposal);
        if (policy.HopperRecoveryHpAllowance.HasValue && proposal.HopperAlternative is { } alternate)
            replayed = replayed.MergeHopperEvidence(Replay(alternate));
        return replayed;
    }

    internal static SolverResult ReplayContinuation(CombatRootSnapshot root, SolverDisplayNames names,
        BattleDamageSnapshot damage, SearchPolicySnapshot policy, SolverResult previous, CancellationToken token)
    {
        if (policy.IncludeTurnSetup || previous.ReusedFromTurn == null || previous.StartTurnNumber != root.StartTurnNumber
            || previous.CompleteVictoryCost == null) throw new InvalidDataException("No winning continuation for this playable turn.");
        var suffix = previous.BestNode.Actions.Where(a => a.Turn >= root.StartTurnNumber).ToArray();
        return ReplayPlan(root, names, damage, policy, previous, suffix, null, true, token);
    }

    internal static SolverResult VerifyBridgedVictory(CombatRootSnapshot root, SolverDisplayNames names,
        BattleDamageSnapshot damage, SearchPolicySnapshot policy, SolverResult play, CombatBeamSolver.SetupReceipt setup,
        CancellationToken token)
    {
        SolverResult Replay(SolverResult proposal)
        {
            if (!policy.IncludeTurnSetup || proposal.StartTurnNumber != root.StartTurnNumber ||
                proposal.ComparisonRootState != setup.Play.StateText || proposal.TurnSetupChoices.Count != 0 ||
                proposal.TurnSetupPlayState != null || proposal.CompleteVictoryCost is not { } cost ||
                proposal.HopperRecoveryHpAllowance != policy.HopperRecoveryHpAllowance ||
                proposal.BestNode.ActionCount != proposal.BestNode.Actions.Count)
                throw new InvalidDataException("Cached Play plan has no matching setup receipt.");
            return ReplayPlan(root, names, damage, policy, proposal, proposal.BestNode.Actions, cost, false, token, setup);
        }
        var result = Replay(play);
        return policy.HopperRecoveryHpAllowance.HasValue && play.HopperAlternative is { } other
            ? result.MergeHopperEvidence(Replay(other)) : result;
    }

    private static SolverResult ReplayPlan(CombatRootSnapshot root, SolverDisplayNames names, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, SolverResult proposal, IReadOnlyList<PlanAction> actions, WinCost? claimed, bool continuation,
        CancellationToken token, CombatBeamSolver.SetupReceipt? setup = null)
    {
        // Materialize all annotations, snapshots and continuation stamps locally. The fixed
        // prefix verifier admits only a complete, legal victory; it cannot search for a suffix.
        var replayPolicy = policy with { Interaction = null, ReplayWork = null, RequestWorkTotals = null,
            PrimaryIncumbents = null, PrimaryIlsNodeLimit = null, LocalLane = null, VictoryExits = null, MemoryPressureSignal = new(), RouteAdoptionCancellationToken = token };
        var replay = new CombatBeamSolver(root, names, damage, replayPolicy, token, searchProfile: policy.Profile,
            fixedPrefixActions: actions) { VerificationRoute = proposal, VerifyPlayableSuffix = continuation, RequiredSetup = setup }.Solve();
        if (replay.CompleteVictoryCost is not { } observed || claimed is { } expected && observed != expected
            || observed.KillTurn != proposal.CombatEndedTurn || replay.Snapshot.PlayerHp != proposal.Snapshot.PlayerHp
            || !continuation && proposal.TerminalKey is { } key && replay.TerminalKey != key
            || replay.BestNode.ActionCount != actions.Count
            || replay.ProjectedBattlePotionCount != proposal.ProjectedBattlePotionCount)
            throw new InvalidDataException("Worker victory disagrees with local combat replay.");
        if (!policy.IncludeTurnSetup)
        {
            replay.ComparisonRootState = root.ContinuationStamp.StateText;
            replay.ComparisonQuality = CombatSearchCoordinator.CapturePortfolioQuality(root, policy, replay);
        }
        return replay;
    }
}
