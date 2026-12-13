using System.Diagnostics;

namespace CombatSolver;

// One frozen combat, one foreground budget, and optional background refinement.
internal static class TeamSearchSession
{
    private static readonly object SettingsGate = new();
    private static event Action? BackgroundPolicyChanged;

    internal static bool AllAliveVictory(TeamSearchResult? route)
        => route is { Won: true, Terminal: true, Members.Length: > 0 } &&
            route.Members.All(m => m.HpAfter > 0);

    // Check the same per-seat lower bounds as TeamPotionSearch.ReachedMinimum.
    // A verified forced use must belong to that seat. An automatic revive cannot pay for it.
    internal static bool PolicyOptimal(TeamSearchResult route, IReadOnlyList<TeamPotionDirective> directives)
        => AllAliveVictory(route) && route.TurnsAdvanced == 0 && !TeamHopperRoutes.Lost(route.HopperForecast) &&
            (!route.HopperAllowance.HasValue || route.HopperRoutes is { Recovery: not null, Escape: not null }) &&
            TeamPotionPolicy.AllowsResult(directives, route.Actions, true) &&
            route.Members.All(m => m.HpLost == 0 && m.DirectKillHpLost == 0 &&
                m.PotionsUsed.Length == directives.Count(d => d.ActorId == m.PlayerId && d.Directive == SolverPotionDirective.Force));

    internal static bool CheckCandidate(TeamDecisionRoot root, TeamSearchResult candidate, CancellationToken token,
        out TeamChoiceTokens plans)
    {
        HopperTheftForecast? forecast = null;
        plans = new TeamChoiceTokens(root.Fingerprint);
        bool rankMatches = false;
        if (!TeamPotionSearch.TryReplayDetailed(root, candidate.Actions, out var after, out bool won, out bool terminal,
            token, f => forecast = f, plans, (hp, effective, phases) => rankMatches =
                hp == candidate.RemainingEnemyHp && effective == candidate.EffectiveEnemyHp && phases == candidate.TurnsAdvanced)
            || !rankMatches || won != candidate.Won || terminal != candidate.Terminal ||
            candidate.HopperAllowance.HasValue && won && (forecast == null || candidate.HopperForecast == null ||
                !forecast.SameAs(candidate.HopperForecast)) || after.Length != candidate.Members.Length) return false;
        for (int i = 0; i < after.Length; ++i)
        {
            var actual = after[i];
            var claimed = candidate.Members[i];
            if (actual.PlayerId != claimed.PlayerId || actual.HpLost != claimed.HpLost ||
                actual.DirectKillHpLost != claimed.DirectKillHpLost || actual.HpRecovered != claimed.HpRecovered ||
                actual.HpAfter != claimed.HpAfter || !actual.PotionsUsed.SequenceEqual(claimed.PotionsUsed)) return false;
        }
        return true;
    }

    internal static void SettingsChanged(SolverSettingsData old, SolverSettingsData current)
    {
        if (old.QuickThinking != current.QuickThinking) TeamAdviceSession.QuickThinkingChanged(current.QuickThinking);
        if (old.BackgroundMode == current.BackgroundMode &&
            old.BackgroundTimeLimitSeconds == current.BackgroundTimeLimitSeconds) return;
        lock (SettingsGate) BackgroundPolicyChanged?.Invoke();
    }

    internal static Task RunAsync(TeamDecisionRoot root, TeamDecisionRoot checkRoot, TeamWorkerRequest? archive,
        SolverSearchProfile profile, Action<TeamSearchResult> publish, Action backgroundStarted, CancellationToken token)
        => RunAsync(root, checkRoot, archive, profile, SolverSettings.ResolveTeamSearchOptions(SolverSettings.Current),
            null, publish, backgroundStarted, token);

    internal static TeamSearchResult RestrictRetained(TeamSearchResult prior, string root, TeamSearchOptions options)
    {
        var exits = prior.NativeExits.Where(e => e.Root == root &&
            TeamPotionPolicy.AllowsResult(options.PotionDirectives, e.Actions, true)).DistinctBy(e => e.Id).ToArray();
        var routes = prior.HopperRoot == root && prior.HopperAllowance == options.HopperRecoveryHpAllowance
            ? prior.HopperRoutes : null;
        if (routes != null)
        {
            TeamHopperWitness? Valid(TeamHopperWitness? witness) => witness != null &&
                TeamPotionPolicy.AllowsResult(options.PotionDirectives, witness.Actions, true) ? witness : null;
            var recovery = Valid(routes.Recovery);
            var escape = Valid(routes.Escape);
            routes = recovery == null && escape == null ? null : routes with { Recovery = recovery, Escape = escape };
        }
        var allowance = prior.HopperForecast != null ? options.HopperRecoveryHpAllowance : null;
        return prior with
        {
            NativeExits = exits,
            ExitCandidates = [],
            HopperRoutes = routes,
            HopperAllowance = allowance,
            Verdict = exits.Length == 0 ? Api.CombatVerdict.Unknown : Api.CombatVerdict.Winnable,
            Proof = exits.Length == 0 ? null : "native-team-combat-won",
            Complete = prior.Complete && (prior.HopperRoot == null || prior.HopperRoot == root)
                && prior.HopperAllowance == allowance && exits.Length == prior.NativeExits.Length,
            NativeVerificationBoundary = null,
            NativeCandidatesSubmitted = 0
        };
    }

    internal static Task RunAsync(TeamDecisionRoot root, TeamDecisionRoot checkRoot, TeamWorkerRequest? archive,
        SolverSearchProfile profile, TeamSearchOptions options, TeamSearchResult? retained,
        Action<TeamSearchResult> publish, Action backgroundStarted, CancellationToken token)
        => RunPreparedAsync(root, checkRoot, Task.FromResult(archive), profile, options, retained, publish, backgroundStarted, token);

    internal static async Task RunPreparedAsync(TeamDecisionRoot root, TeamDecisionRoot checkRoot, Task<TeamWorkerRequest?> preparation,
        SolverSearchProfile profile, TeamSearchOptions options, TeamSearchResult? retained,
        Action<TeamSearchResult> publish, Action backgroundStarted, CancellationToken token,
        WorkerActivity? request = null, int? seed = null, ThinkingWindow? thinking = null,
        Action<bool>? verifying = null)
    {
        var clock = thinking ?? new ThinkingWindow(profile.SoftTimeBudgetMilliseconds, SolverSettings.Current.QuickThinking, team: true);
        if (root.Fingerprint != checkRoot.Fingerprint || root.BattleId != checkRoot.BattleId)
            throw new InvalidOperationException("Team search and replay roots differ.");
        if (root.NativeRoot != null && ReferenceEquals(root.NativeRoot, checkRoot.NativeRoot))
            checkRoot = root.ForkForVerification();
        var activity = request ?? new WorkerActivity("team");
        int startedLanes = 0;
        void Started(int index)
        {
            int bit = 1 << index;
            if ((Interlocked.Or(ref startedLanes, bit) & bit) == 0) activity.EnterLane();
        }
        var seeds = new SearchSeedSequence(seed ?? (SolverSettings.SearchThreadLimit > 1 ? 17 : Random.Shared.Next()));
        var slice = TimeSpan.FromMilliseconds(profile.SoftTimeBudgetMilliseconds);
        // Search and receipt verification share the same wall clock, including scheduler waits.
        TimeSpan? activeDeadline = slice;
        TimeSpan nativeTimeUsed = TimeSpan.Zero;
        var validation = new object();
        var candidates = new TeamExitCandidates();
        if (retained?.HopperRoot is { } previousRoot && previousRoot != root.Fingerprint) retained = null;
        if (retained != null) retained = RestrictRetained(retained, root.Fingerprint, options);
        TeamHopperRoutes? hopperRoutes = retained?.HopperRoutes;
        var nativeExits = retained?.NativeExits.ToDictionary(e => e.Id) ?? [];
        bool certifiedLoss = false;
        var attempted = new List<TeamAction[]>();
        // An earlier empty boundary is a status message, not an evaluated route.
        TeamSearchResult? best = retained is { Members.Length: > 0 } &&
            TeamPotionPolicy.AllowsResult(options.PotionDirectives, retained.Actions, retained.Terminal) ? retained : null;
        if (AllAliveVictory(best)) clock.Improved(clock.ElapsedMs);
        int remainingNodes = profile.MaxExpandedNodes;
        bool foreground = true;
        int refineMs = 5_000;
        bool AutomaticWait() => clock.Automatic && !clock.Quick;
        bool StopHelpers() => (foreground || AutomaticWait()) && !clock.Quick &&
            clock.LastImprovement >= 0 && clock.Remaining(clock.ElapsedMs) == 0;
        bool reportedBoundary = false;
        const string emptyBudget = "本轮搜索预算已用完，尚未获得可复核的团队路线。";
        TeamExplorationStats totals = default;
        TeamSearchResult EmptyBudget() => new([], [], emptyBudget, false, false, 0)
        {
            BoundaryKind = TeamBoundaryKind.BudgetExhausted,
            Exploration = totals.Add(TeamBoundaryKind.BudgetExhausted)
        };
        void ReportEmptyBudget()
        {
            if (certifiedLoss || best != null || reportedBoundary || token.IsCancellationRequested) return;
            reportedBoundary = true;
            publish(EmptyBudget());
        }
        TimeSpan backgroundStart = default;
        bool reclaimLocal = false;
        while (!token.IsCancellationRequested && best?.Complete != true)
        {
            using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
            SolverSettingsData settings;
            lock (SettingsGate)
            {
                if (!foreground) BackgroundPolicyChanged += Interrupt;
                settings = SolverSettings.Current;
            }
            void Interrupt() => _ = window.CancelAsync();
            try
            {
                if (!foreground && settings.BackgroundMode == BackgroundSearchMode.Off) break;
                bool waiting = !foreground && AutomaticWait();
                bool limited = foreground || waiting || settings.BackgroundMode == BackgroundSearchMode.RemainingBudget;
                int nodes = limited ? remainingNodes : profile.MaxExpandedNodes;
                if (nodes <= 0) break;
                TimeSpan? deadline = limited ? slice :
                    settings.BackgroundTimeLimitSeconds is { } limit ? backgroundStart + TimeSpan.FromSeconds(limit) : null;
                if (waiting && settings.BackgroundMode == BackgroundSearchMode.WhileStateUnchanged &&
                    settings.BackgroundTimeLimitSeconds is { } seconds)
                    deadline = TimeSpan.FromTicks(Math.Min(slice.Ticks, (backgroundStart + TimeSpan.FromSeconds(seconds)).Ticks));
                activeDeadline = deadline;
                if (deadline.HasValue)
                {
                    var available = deadline.Value - clock.Elapsed;
                    if (available <= TimeSpan.Zero) break;
                    window.CancelAfter(available);
                }
                using var cpu = await SearchWorkScheduler.AcquireAsync(foreground ? SearchWorkKind.ForegroundCombat
                    : SearchWorkKind.RefineCurrentCombat, window.Token).ConfigureAwait(false);
                var budget = deadline.HasValue ? TimeSpan.FromTicks(Math.Min((deadline.Value - clock.Elapsed).Ticks, slice.Ticks)) : slice;
                if (waiting)
                {
                    int left = Math.Min(refineMs, clock.Remaining(clock.ElapsedMs));
                    budget = TimeSpan.FromTicks(Math.Min(budget.Ticks, TimeSpan.FromMilliseconds(left).Ticks));
                    refineMs = Math.Min(profile.SoftTimeBudgetMilliseconds, refineMs * 2);
                }
                if (budget <= TimeSpan.Zero) break;
                bool hasReplay = !preparation.IsCompleted || await preparation.ConfigureAwait(false) != null;
                if (hasReplay && attempted.Count < TeamExitCandidates.Limit)
                    budget -= TimeSpan.FromTicks(Math.Min(TimeSpan.FromSeconds(5).Ticks, budget.Ticks * 2 / 5));

                using var workersStop = CancellationTokenSource.CreateLinkedTokenSource(cpu.Token);
                var tokenForSlice = workersStop.Token;
                int checks = 0;
                long checkTicks = 0;
                void Offer(TeamSearchResult candidate)
                {
                    lock (validation)
                    {
                        foreach (var exit in candidate.ExitCandidates)
                            if (TeamPotionPolicy.AllowsResult(options.PotionDirectives, exit.Actions, true)) candidates.Offer(exit);
                    }
                    if (candidate.Members.Length == 0 || tokenForSlice.IsCancellationRequested ||
                        !TeamPotionPolicy.AllowsResult(options.PotionDirectives, candidate.Actions, candidate.Terminal)) return;
                    lock (validation)
                    {
                        var previousRoutes = hopperRoutes;
                        hopperRoutes = TeamHopperVerification.Merge(hopperRoutes, candidate.HopperRoutes, checkRoot, options, tokenForSlice);
                        candidate = candidate with { HopperRoutes = hopperRoutes, HopperRoot = hopperRoutes == null ? null : root.Fingerprint,
                            HopperAllowance = checkRoot.NativeRoot?.HopperForecast != null ? options.HopperRecoveryHpAllowance : null };
                        int comparison = best == null ? -1 : TeamAdviceSearch.Compare(candidate, best);
                        bool newProof = comparison == 0 && candidate.Complete && !best!.Complete;
                        if (comparison >= 0 && !newProof)
                        {
                            if (!ReferenceEquals(previousRoutes, hopperRoutes) && best != null)
                            {
                                best = best with { HopperRoutes = hopperRoutes, HopperRoot = root.Fingerprint };
                                if (AllAliveVictory(best)) clock.Improved(clock.ElapsedMs);
                                publish(best);
                            }
                            return;
                        }
                        long started = Stopwatch.GetTimestamp();
                        checks++;
                        try
                        {
                            if (!CheckCandidate(checkRoot, candidate, tokenForSlice, out var plans))
                            {
                                totals = totals.Add(TeamBoundaryKind.ReplayMismatch);
                                return;
                            }
                            if (tokenForSlice.IsCancellationRequested) return;
                            activity.Verified();
                            if (comparison < 0) candidate.MarkImproved?.Invoke();
                            // An equal-ranked independently replayed optimum proves the same bound
                            // for the route already shown; keep its actions and per-seat costs.
                            best = newProof ? best! with { Complete = true, Boundary = null, BoundaryKind = TeamBoundaryKind.None, HopperRoutes = hopperRoutes }
                                : candidate with { PreparedChoices = plans, MarkImproved = null };
                            if (AllAliveVictory(best) && (comparison < 0 || !ReferenceEquals(previousRoutes, hopperRoutes)))
                                clock.Improved(clock.ElapsedMs);
                            if (nativeExits.Count > 0) best = best with { Verdict = Api.CombatVerdict.Winnable,
                                Proof = "native-team-combat-won", NativeExits = nativeExits.Values.ToArray(), NativeCandidatesSubmitted = attempted.Count };
                            publish(best);
                        }
                        finally { checkTicks += Stopwatch.GetTimestamp() - started; }
                    }
                }

                TeamAction[]? route = best is { Won: true } && best.Members.All(member => member.HpAfter > 0)
                    ? best.Actions : null;
                var searchEnd = clock.Elapsed + budget;
                int threads = SolverSettings.SearchThreadLimit;
                int localCount = TeamLocalPortfolio.Capacity(root, nodes, threads);
                int lanes = !reclaimLocal && hasReplay && budget.TotalMilliseconds > WorkerPortfolio.MinimumWorkerWindowMs
                    ? Math.Min(nodes / 2 - (localCount - 1), threads - localCount) : 0;
                reclaimLocal = false;
                int laneShare = nodes / 2 / Math.Max(1, lanes + localCount - 1);
                var localSeeds = new int[localCount];
                for (int i = 0; i < localCount; ++i) localSeeds[i] = seeds.Reserve();
                using var admissionStop = CancellationTokenSource.CreateLinkedTokenSource(tokenForSlice);
                async Task<(int Started, Task<TeamWorkerUsage> Completion)> Admit()
                {
                    if (lanes > 0)
                    {
                        TeamWorkerRequest? archive;
                        try { archive = await preparation.WaitAsync(admissionStop.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (admissionStop.IsCancellationRequested) { archive = null; }
                        if (archive != null && !admissionStop.IsCancellationRequested)
                            return TeamWorkerPortfolio.Start(archive with { Options = options, Incumbent = route },
                                lanes, laneShare, searchEnd - clock.Elapsed, seeds, Offer, tokenForSlice, activity);
                    }
                    return (0, Task.FromResult(default(TeamWorkerUsage)));
                }
                var admission = Admit();
                // Before the replay is ready only the auxiliary quota is provisional.
                // The local search never waits for serialization, even if the writer stalls.
                int reserved = admission.IsCompletedSuccessfully ? admission.Result.Started : lanes;
                int localNodes = nodes - reserved * laneShare;
                TeamSearchResult? result = null;
                TeamWorkerUsage usage;
                try
                {
                    var localBudget = searchEnd - clock.Elapsed;
                    if (localBudget > TimeSpan.Zero)
                    {
                        result = TeamLocalPortfolio.Solve(root, localNodes, localBudget, localSeeds,
                            laneShare, options, route, activity, Started, Offer, tokenForSlice,
                            message => Entry.Logger.Info(message), main =>
                            {
                                if (!foreground) return;
                                clock.FinishPrimary(clock.ElapsedMs);
                                if (!clock.Quick) Offer(main);
                            }, StopHelpers);
                    }
                }
                finally
                {
                    admissionStop.Cancel();
                    if (cpu.Token.IsCancellationRequested || result == null) workersStop.Cancel();
                    var workers = await admission.ConfigureAwait(false);
                    while (!workers.Completion.IsCompleted && !workersStop.IsCancellationRequested)
                    {
                        if (StopHelpers()) { workersStop.Cancel(); break; }
                        await Task.WhenAny(workers.Completion, Task.Delay(100)).ConfigureAwait(false);
                    }
                    usage = await workers.Completion.ConfigureAwait(false);
                    Entry.Logger.Info($"[CombatSolver/Workers] {activity.Snapshot()}");
                    // A preempted local lane may never return its counter. Reserve its full share in that case.
                    long charged = (long)(result?.Transitions ?? localNodes) + usage.Transitions + usage.UnreportedQuota;
                    if (charged > nodes) throw new InvalidOperationException("Team search exceeded the slice budget.");
                    remainingNodes = (int)Math.Max(0L, remainingNodes - charged);
                }
                token.ThrowIfCancellationRequested();
                if (result != null)
                {
                    if (result.Verdict == Api.CombatVerdict.ProvenUnwinnable && root.ReviewedEndgame)
                    { certifiedLoss = true; publish(result); break; }
                    Offer(result);
                    totals += result.Exploration + usage.Exploration;
                    if (best == null)
                    {
                        reportedBoundary = true;
                        if (tokenForSlice.IsCancellationRequested) publish(EmptyBudget());
                        else publish(result.Members.Length == 0
                            ? result with { Exploration = totals, Boundary = result.BoundaryKind == TeamBoundaryKind.BudgetExhausted ? emptyBudget : result.Boundary }
                            : result with { Actions = [], Members = [], Won = false, Complete = false, Terminal = false,
                                Exploration = totals, BoundaryKind = TeamBoundaryKind.ReplayMismatch,
                                Boundary = "候选路线未通过整场重放" });
                    }
                    else
                    {
                        // Equal rank can represent another action order, even a different seat.
                        if (!best.Terminal && TeamPotionSearch.SameRoute(best.Actions, result.Actions))
                            best = best with { Boundary = result.Boundary, BoundaryKind = result.BoundaryKind };
                        best = best with { Exploration = totals, Transitions = result.Transitions,
                            Restarts = result.Restarts, ValueCuts = result.ValueCuts };
                        publish(best);
                    }
                }
                Entry.Logger.Info($"[CombatSolver/TeamSearch] slice foreground={foreground} localTransitions={result?.Transitions} " +
                    $"workerFinalTransitions={usage.Transitions} workerUnreportedQuota={usage.UnreportedQuota} " +
                    $"verificationCount={checks} verificationMs={checkTicks * 1000 / Stopwatch.Frequency} valueCuts={result?.ValueCuts}");
                if (best?.Complete == true || result != null && result.Transitions + (long)usage.Transitions + usage.UnreportedQuota == 0) break;
                // Reuse denied reservations once within the same foreground deadline.
                if (foreground && usage.Started < reserved && remainingNodes > 0 && clock.Elapsed < searchEnd)
                {
                    reclaimLocal = true;
                    continue;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // On a deadline, settings change or scheduler preemption, keep the last verified route.
            }
            finally
            {
                if (!foreground)
                    lock (SettingsGate) BackgroundPolicyChanged -= Interrupt;
            }
            await VerifyCandidates().ConfigureAwait(false);
            if (AutomaticWait() && (remainingNodes == 0 || clock.Remaining(clock.ElapsedMs) == 0)) break;
            if (foreground)
            {
                ReportEmptyBudget();
                if (SolverSettings.Current.BackgroundMode == BackgroundSearchMode.Off) break;
                foreground = false;
                backgroundStart = clock.Elapsed;
                backgroundStarted();
            }
            else if (!AutomaticWait()) await Task.Delay(100, token).ConfigureAwait(false);
        }
        ReportEmptyBudget();
        await VerifyCandidates().ConfigureAwait(false);

        async Task VerifyCandidates()
        {
            if (best is not { Won: true } || token.IsCancellationRequested) return;
            verifying?.Invoke(true);
            try { await VerifyExits().ConfigureAwait(false); }
            finally { verifying?.Invoke(false); }
        }

        async Task VerifyExits()
        {
            if (best is not { Won: true } || token.IsCancellationRequested) return;
            var available = activeDeadline is { } limit ? limit - clock.Elapsed : TimeSpan.FromSeconds(30) - nativeTimeUsed;
            if (AutomaticWait()) available = TimeSpan.FromMilliseconds(Math.Min(available.TotalMilliseconds, clock.Remaining(clock.ElapsedMs)));
            if (available <= TimeSpan.Zero) return;
            var started = clock.Elapsed;
            TeamWorkerRequest? archive;
            try { archive = await preparation.WaitAsync(available, token).ConfigureAwait(false); }
            catch (TimeoutException) { archive = null; }
            finally { nativeTimeUsed += clock.Elapsed - started; }
            if (archive == null)
            {
                if (best.NativeExits.Length == 0 && best.NativeVerificationBoundary == null)
                {
                    best = best with { NativeVerificationBoundary = "native_root_unavailable" };
                    publish(best);
                }
                return;
            }
            var beltAlternatives = candidates.All.Where(c => !TeamPotionSearch.SameRoute(c.Actions, best.Actions))
                .Select(c => c.Actions);
            // Only unrestricted background refinement has an independent total replay allowance.
            // Waits and failed verification attempts also consume that allowance.
            var routes = beltAlternatives.Prepend(best.Actions).Where(actions =>
                !attempted.Any(a => TeamPotionSearch.SameRoute(actions, a)) &&
                !nativeExits.Values.Any(e => TeamPotionSearch.SameRoute(actions, e.Actions))).Take(4).ToArray();
            foreach (var actions in routes)
            {
                if (attempted.Count >= TeamExitCandidates.Limit || !foreground && SolverSettings.Current.BackgroundMode == BackgroundSearchMode.Off) break;
                var remaining = activeDeadline is { } end ? end - clock.Elapsed : TimeSpan.FromSeconds(30) - nativeTimeUsed;
                if (AutomaticWait()) remaining = TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds, clock.Remaining(clock.ElapsedMs)));
                if (remaining <= TimeSpan.Zero || token.IsCancellationRequested) break;
                attempted.Add(actions);
                var verifyStarted = clock.Elapsed;
                var exit = await TeamWorkerPortfolio.VerifyAsync(archive, actions, token, remaining).ConfigureAwait(false);
                nativeTimeUsed += clock.Elapsed - verifyStarted;
                if (exit == null || !nativeExits.TryAdd(exit.Id, exit)) continue;
                best = best with { Verdict = Api.CombatVerdict.Winnable, Proof = "native-team-combat-won", NativeExits = nativeExits.Values.ToArray(), NativeCandidatesSubmitted = attempted.Count };
                publish(best);
            }
            if (best.NativeCandidatesSubmitted != attempted.Count || nativeExits.Count == 0 && best.NativeVerificationBoundary == null)
            {
                best = best with { NativeCandidatesSubmitted = attempted.Count,
                    NativeVerificationBoundary = nativeExits.Count == 0 ? "native_victory_unverified" : null };
                publish(best);
            }
        }
    }
}
