using System.Diagnostics;

namespace CombatSolver;

internal static partial class WorkerPortfolio
{
    // Local A10 cold-start measurements include restoring the game model and the combat root.
    internal const int MinimumWorkerWindowMs = 3500;

    internal static bool HasWorkerWindow(int remainingMs, long elapsedMs, bool primaryFinished,
        bool hasVictory, bool provedOptimal, bool refining)
    {
        if (remainingMs <= MinimumWorkerWindowMs || provedOptimal) return false;
        if (hasVictory && !refining) return false;
        return elapsedMs >= 1000 || primaryFinished && !hasVictory;
    }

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
        return SolveAllocated(template, childCount, root, names, damage, policy, lease.Token, progress, gc);
    }

    private static SolverResult SolveWithWorkers(Task<WorkerRequest?> capture, int childCount, int primaryReserve,
        CombatRootSnapshot root, SolverDisplayNames names, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, CancellationToken token, CancellationToken auxiliaryToken,
        Action<SolverProgress>? progress, bool refining,
        SearchSeedSequence seeds, WorkerActivity activity, Action<WinCost>? primaryVictory)
    {
        int totalMs = policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds;
        int totalNodes = policy.Profile.MaxExpandedNodes;
        if (Entry.IsPreCombatWorker || childCount <= 0 || totalNodes <= childCount || totalMs <= MinimumWorkerWindowMs)
        {
            var local = CombatSearchCoordinator.Solve(root, names, damage, policy, token, progress);
            RecordPrimary(local);
            return local;
        }

        long started = Stopwatch.GetTimestamp();
        long deadline = started + (long)Math.Ceiling(totalMs * (Stopwatch.Frequency / 1000d));
        TimeSpan Elapsed() => Stopwatch.GetElapsedTime(started);
        int Remaining() => (int)Math.Clamp(Math.Ceiling(Stopwatch.GetElapsedTime(
            Stopwatch.GetTimestamp(), deadline).TotalMilliseconds), 0, totalMs);
        int share = 0, primaryLimit = totalNodes;
        bool admissionAttempted = false;
        List<(IWorkerSession Session, Mailbox Mailbox, WorkerTrace Trace)> lanes = [];
        SolverResult? bestChild = null;
        SolverProgress? lastProgress = null;
        int version = -1; // -1 belongs to the previous request, positive versions to the primary search.
        try
        {
            var primaryPolicy = policy with { PrimaryIlsNodeLimit = () => ProvenOptimal(bestChild) ? 0 : primaryLimit };
            var work = CombatSearchCoordinator.Solve(root, names, damage, primaryPolicy, token, OnPrimaryProgress);
            RecordPrimary(work);
            if (work.ResultScope == SolverResultScope.SearchCompletion)
                AdmitChildren((int)Math.Min(totalNodes, work.TotalExpandedNodes), true,
                    work.CompleteVictoryCost.HasValue, ProvenOptimal(work));
            if (lanes.Count == 0) return work;

            // An early primary stall leaves the children their original wall-clock window.
            // A pinned UI selection owns its route, even if a newer member subsequently wins.
            while (!auxiliaryToken.IsCancellationRequested && Remaining() > 0
                && !ProvenOptimal(work) && !ProvenOptimal(bestChild))
            {
                token.ThrowIfCancellationRequested();
                DrainVictories();
                if (lanes.All(lane => lane.Session.Completion.IsCompleted))
                {
                    DrainVictories(); // callbacks publish before Completion
                    break;
                }
                auxiliaryToken.WaitHandle.WaitOne(Math.Min(25, Remaining()));
            }
            token.ThrowIfCancellationRequested();
            var selected = work;
            if (policy.Interaction?.CurrentTakeoverRequest is { Kind: SearchTakeoverKind.AdoptRoute, RouteAdoptionSeed: { } pinned })
                selected = pinned.Materialize().ForNewRequest(SolverResultScope.RouteAdoption, work);
            else if (policy.Interaction?.CurrentTakeoverRequest == null && work.ResultScope == SolverResultScope.SearchCompletion
                && bestChild?.CompleteVictoryCost is { } childCost
                && (work.CompleteVictoryCost is not { } primaryCost || childCost.CompareTo(primaryCost) < 0))
                selected = bestChild.ForNewRequest(SolverResultScope.SearchCompletion, work);
            selected = selected.MergeHopperEvidence(work).MergeHopperEvidence(bestChild);
            long primaryExpanded = work.TotalExpandedNodes;
            long childExpanded = ReportedChildNodes();
            long knownNodes = primaryExpanded + childExpanded;
            long childTransitions = lanes.Sum(lane => lane.Session.TotalTransitions ?? 0);
            selected.TotalTransitionCount = work.TotalTransitionCount + childTransitions;
            selected.UnreportedWorkerNodeQuota = (long)share * lanes.Count(lane => !lane.Session.ExpandedNodes.HasValue);
            selected.SingleSessionSearch = false;
            selected.TotalExpandedNodes = knownNodes;
            selected.TotalSearchElapsed = Elapsed();
            selected.RequestBudget = new(knownNodes, totalNodes, (long)Elapsed().TotalMilliseconds, totalMs);
            policy.Diagnostics.Info($"[CombatSolver/Workers] primary_nodes={primaryExpanded} child_node_quota={share} " +
                $"children={lanes.Count} reported_child_nodes={childExpanded} reported_child_transitions={childTransitions} " +
                $"children_without_transition_count={lanes.Count(l => !l.Session.TotalTransitions.HasValue)} children_without_final_count={lanes.Count(l => !l.Session.ExpandedNodes.HasValue)}");
            return selected;
        }
        finally
        {
            foreach (var lane in lanes) lane.Session.Dispose();
        }

        bool ProvenOptimal(SolverResult? result) => result?.ProvedIlsOptimum == true || WinCost.PolicyOptimal(result?.CompleteVictoryCost);

        void RecordPrimary(SolverResult result)
        {
            activity.AddTransitions(result.TotalTransitionCount);
            // Final selection replays the plan even when the progress throttle
            // suppressed its first victory. Credit it before merging OS workers.
            if (result.ResultScope == SolverResultScope.SearchCompletion && result.CompleteVictoryCost is { } cost)
                primaryVictory?.Invoke(cost);
        }

        long ReportedChildNodes() => lanes.Sum(lane => Math.Clamp(lane.Session.ExpandedNodes ?? 0, 0, share));

        void AdmitChildren(int consumed, bool primaryFinished, bool hasVictory, bool provedOptimal)
        {
            if (admissionAttempted || auxiliaryToken.IsCancellationRequested ||
                !HasWorkerWindow(Remaining(), (long)Elapsed().TotalMilliseconds, primaryFinished, hasVictory, provedOptimal, refining)) return;
            if (!capture.IsCompletedSuccessfully || capture.Result is not { } template ||
                template.RootState != root.ContinuationStamp.StateText ||
                template.IncludeTurnSetup != policy.IncludeTurnSetup) return;
            admissionAttempted = true;
            // A completed unsuccessful primary releases its entire unspent quota to the children.
            int unspent = totalNodes - consumed;
            share = (primaryFinished ? unspent : Math.Min(unspent, totalNodes - primaryReserve)) / childCount;
            if (policy.LocalLane is { } lane)
                share = Math.Min(share, (lane.Limit - Math.Max(consumed, primaryFinished ? 0 : primaryReserve)) / childCount);
            if (share <= 0) return;
            for (int i = 1; i <= childCount && Remaining() > MinimumWorkerWindowMs; i++)
            {
                token.ThrowIfCancellationRequested();
                int seed = seeds.Reserve();
                var request = template with { RequestId = Guid.NewGuid(), Seed = seed, Nodes = share,
                    TimeMs = Remaining(), DeadlineTimestamp = deadline, IlsSeedCount = SearchSeedSequence.BlockSize };
                var mailbox = new Mailbox();
                var trace = activity.Request();
                if (WorkerProcess.TryStart(request, auxiliaryToken, mailbox.Offer, out var session, trace))
                    lanes.Add((session!, mailbox, trace));
            }
            // Debit only accepted workers. Both admission and the ILS limit check run on the primary thread.
            primaryLimit = totalNodes - share * lanes.Count;
            policy.Diagnostics.Info($"[CombatSolver/Workers] admission elapsed_ms={(long)Elapsed().TotalMilliseconds} " +
                $"primary_finished={primaryFinished} consumed_nodes={consumed} children={lanes.Count} child_node_quota={share}");
        }

        void OnPrimaryProgress(SolverProgress update)
        {
            AdmitChildren(update.ExpandedNodes, false, update.CompleteVictoryCost.HasValue, WinCost.PolicyOptimal(update.CompleteVictoryCost));
            if (lanes.Count != 0)
                primaryLimit = totalNodes - (int)lanes.Sum(l => l.Session.Completion.IsCompleted
                    && l.Session.ExpandedNodes is { } used ? Math.Clamp(used, 0, share) : share);
            lastProgress = update with { ExpandedNodes = (int)Math.Min(int.MaxValue, update.ExpandedNodes + ReportedChildNodes()),
                MaxNodes = totalNodes, ElapsedMilliseconds = (long)Elapsed().TotalMilliseconds, RequestBudgetMilliseconds = totalMs };
            progress?.Invoke(lastProgress);
            if (!WinCost.PolicyOptimal(update.CompleteVictoryCost)) DrainVictories();
        }

        void DrainVictories()
        {
            foreach (var lane in lanes)
            {
                if (ProvenOptimal(bestChild) || Remaining() <= 0 || auxiliaryToken.IsCancellationRequested) return;
                var bytes = lane.Mailbox.Take();
                if (bytes == null) continue;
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
                if (bestChild != null)
                {
                    checkedRoute = SolverResult.SelectVictory(checkedRoute, bestChild);
                    if (ReferenceEquals(checkedRoute, bestChild)) continue;
                }
                activity.Verified();
                if (lastProgress?.CompleteVictoryCost is not { } previous ||
                    checkedRoute.CompleteVictoryCost!.Value.CompareTo(previous) < 0) lane.Trace.Contributed();
                bestChild = checkedRoute;
                if (WinCost.PolicyOptimal(checkedRoute.CompleteVictoryCost))
                    policy.Diagnostics.Info($"[CombatSolver/Workers] stop=policy_optimal_reached cost={checkedRoute.CompleteVictoryCost}");
                policy.Diagnostics.Info($"[CombatSolver/Workers] verified_victory loss={checkedRoute.ProjectedBattleHpLost} turn={checkedRoute.CombatEndedTurn}");
                if (lastProgress == null || progress == null || lastProgress.CompleteVictoryCost is { } local
                    && local.CompareTo(checkedRoute.CompleteVictoryCost!.Value) <= 0
                    && !SolverResult.ImprovesHopperLoss(checkedRoute.HopperRecoveryLoss, lastProgress.SpeculativeRoutePreview?.HopperRecoveryLoss)
                    && !SolverResult.ImprovesHopperLoss(checkedRoute.HopperEscapeLoss, lastProgress.SpeculativeRoutePreview?.HopperEscapeLoss)) continue;
                int candidateVersion = --version;
                var adoption = new SolverRouteAdoptionSeed(candidateVersion, checkedRoute.BestNode.Actions,
                    () => checkedRoute.ForNewRequest(SolverResultScope.RouteAdoption));
                progress(lastProgress with { CurrentBestResult = CombatSearchCoordinator.CapturePortfolioQuality(root, policy, checkedRoute),
                    CurrentTurnPreview = SolverCurrentTurnPreview.FromResult(checkedRoute, candidateVersion),
                    SpeculativeRoutePreview = SolverSpeculativeRoutePreview.FromResult(checkedRoute, candidateVersion),
                    RouteAdoptionSeed = adoption, ElapsedMilliseconds = (long)Elapsed().TotalMilliseconds });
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

    private static SolverResult ReplayPlan(CombatRootSnapshot root, SolverDisplayNames names, BattleDamageSnapshot damage,
        SearchPolicySnapshot policy, SolverResult proposal, IReadOnlyList<PlanAction> actions, WinCost? claimed, bool continuation,
        CancellationToken token)
    {
        // Materialize all annotations, snapshots and continuation stamps locally. The fixed
        // prefix verifier admits only a complete, legal victory; it cannot search for a suffix.
        var replayPolicy = policy with { Interaction = null, ReplayWork = null, RequestWorkTotals = null,
            PrimaryIncumbents = null, PrimaryIlsNodeLimit = null, LocalLane = null, VictoryExits = null, MemoryPressureSignal = new(), RouteAdoptionCancellationToken = token };
        var replay = new CombatBeamSolver(root, names, damage, replayPolicy, token, searchProfile: policy.Profile,
            fixedPrefixActions: actions) { VerificationRoute = proposal, VerifyPlayableSuffix = continuation }.Solve();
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
