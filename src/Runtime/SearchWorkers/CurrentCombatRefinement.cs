using System.Diagnostics;

namespace CombatSolver;

// The foreground session and its result screen have separate lifetimes. Refinement owns no game actions.
internal sealed class CurrentCombatRefinement
{
    // Scheduling only. Missing healing/growth proofs still permit future
    // improvements. Count completed slices, not each publication of the same seed.
    internal sealed class Backoff(int turn, int hpLost, int bottlesUsed)
    {
        private int _equal;
        internal int DelayMs(WinCost? retained, bool first)
        {
            bool cleanFinish = retained is { } win && win.KillTurn == turn &&
                win.Loss == hpLost && win.Potions == bottlesUsed;
            if (!cleanFinish && _equal < 3) return first ? 0 : 100;
            int step = cleanFinish ? 4 + _equal : _equal - 3;
            return 500 << Math.Min(step, 5); // 0.5–16 s, or 8–16 s on a clean immediate kill.
        }

        internal void Observe(WinCost? retained, WinCost? candidate, bool improved)
        {
            _equal = !improved && retained is { } best && candidate is { } next && next.CompareTo(best) == 0
                ? Math.Min(_equal + 1, 8) : 0;
        }
    }

    private static CurrentCombatRefinement? _active;
    private static (string Scope, SearchSeedSequence Seeds)? _lastSeeds;
    private static Task _retiring = Task.CompletedTask;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _token;
    private readonly long _gcBudgetBytes = SolverSettings.Capture().NoGcRegionBudgetBytes;
    private readonly ThinkingWindow _window;
    private readonly Task<WorkerRequest?> _origin;
    private readonly CombatAnalysisSession? _analysis;
    private readonly SolvedRouteCache _cache;
    private readonly CombatRootSnapshot _root;
    private readonly SolverDisplayNames _names;
    private readonly BattleDamageSnapshot _damage;
    private SearchPolicySnapshot _policy;
    private readonly object _publication = new();
    private WinCost? _lastProjected;
    private Task _loop = Task.CompletedTask;
    private CancellationTokenSource? _runStop;
    private SolverResult? _retained;
    private Func<SolverResult, bool>? _publish;
    private long _remainingNodes;
    private long _refinementStarted;
    private bool _begun;
    private bool _workAvailable;
    private Action? _automatic;
    private int _displayedSeconds;
    internal SearchPolicySnapshot Policy => _policy;
    internal static bool IsRunning => Volatile.Read(ref _active) is { _workAvailable: true };
    internal static bool Waiting => _active?._automatic != null;
    internal static bool Owns(SolverResult result) => ReferenceEquals(_active?._retained, result);
    internal static int WaitSeconds => _active is { _automatic: not null } current ? current._displayedSeconds : 0;
    internal static bool WaitingForWin => _active is { _automatic: not null, _retained.CompleteVictoryCost: null };

    internal CurrentCombatRefinement(SolvedRouteCache cache, CombatRootSnapshot root, SolverDisplayNames names,
        BattleDamageSnapshot damage, SearchPolicySnapshot policy, Task<WorkerRequest?> origin)
    {
        _token = _lifetime.Token;
        _cache = cache;
        _root = root;
        _names = names;
        _damage = damage;
        _origin = origin;
        _window = new(policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds, policy.QuickThinking);
        if (_lastSeeds is not { } scope || scope.Scope != cache.VictoryScope)
            _lastSeeds = (cache.VictoryScope, new SearchSeedSequence(policy.Ils!.Seed));
        if (!Entry.IsPreCombatWorker)
            _analysis = new CombatAnalysisSession(cache.VictoryScope, policy, origin, _token);
        _policy = policy with { IlsSeeds = _lastSeeds.Value.Seeds, VictoryExits = _analysis?.Candidates,
            ForegroundWindow = _window };
        Volatile.Write(ref _active, this);
    }

    internal static Task Retire()
    {
        var old = Interlocked.Exchange(ref _active, null);
        CombatAnalysisSession.Retire();
        NextBattleCoordinator.ClearCombat();
        if (old != null)
        {
            old._lifetime.Cancel();
            var runStop = old._runStop;
            _retiring = Task.WhenAll(_retiring.IsCompleted ? Task.CompletedTask : _retiring, old._loop);
            _ = _retiring.ContinueWith(_ => { runStop?.Dispose(); old._lifetime.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return _retiring;
    }

    internal static void SettingsChanged(SolverSettingsData old, SolverSettingsData current)
    {
        if (Volatile.Read(ref _active) is not { } session) return;
        session._window.Quick = current.QuickThinking;
        bool semanticChange = old.SolverDisabled != current.SolverDisabled
            || old.PotionPolicy != current.PotionPolicy || old.PredictPotionReward != current.PredictPotionReward
            || !old.PotionDirectives.SequenceEqual(current.PotionDirectives)
            || old.RelicStrategyEnabled != current.RelicStrategyEnabled || !old.RelicCounterRules.SequenceEqual(current.RelicCounterRules)
            || old.GrowthBudgets != current.GrowthBudgets || old.BrightestFlameMaxHpLossLimit != current.BrightestFlameMaxHpLossLimit
            || old.HopperRecoveryHpAllowance != current.HopperRecoveryHpAllowance
            || old.IgnoreLongTermRewards != current.IgnoreLongTermRewards || old.ActTransitionBossHpStrategy != current.ActTransitionBossHpStrategy
            || old.FinalBossHpStrategy != current.FinalBossHpStrategy || old.AcceptableBattleHpLoss != current.AcceptableBattleHpLoss
            || old.StopAtAcceptableBattleHpLoss != current.StopAtAcceptableBattleHpLoss;
        if (semanticChange)
        {
            Retire();
            return;
        }
        if (old.EnableNextBattlePreview != current.EnableNextBattlePreview)
        {
            lock (session._publication) session._lastProjected = null;
            if (current.EnableNextBattlePreview && session._retained is { } retained) session.Project(retained);
        }
        if (session._begun && (old.BackgroundMode != current.BackgroundMode ||
            old.BackgroundTimeLimitSeconds != current.BackgroundTimeLimitSeconds))
            session.Schedule();
    }

    internal void CompleteAnalysis(SolverResult result) => _analysis?.Complete(result);

    internal void ObserveProgress(SolverProgress progress)
    {
        if (Entry.IsPreCombatWorker || !SolverSettings.Current.EnableNextBattlePreview || _token.IsCancellationRequested
            || !_origin.IsCompletedSuccessfully || _origin.Result == null
            || progress.CompleteVictoryCost is not { } cost || progress.RouteAdoptionSeed == null) return;
        lock (_publication)
            if (_lastProjected is { } incumbent && incumbent.CompareTo(cost) <= 0) return;
        var candidate = progress.RouteAdoptionSeed.Materialize();
        SetComparisonRoot(candidate);
        Project(candidate);
    }

    private void SetComparisonRoot(SolverResult candidate)
    {
        if (_policy.IncludeTurnSetup) return;
        candidate.ComparisonRootState = _root.ContinuationStamp.StateText;
        candidate.ComparisonQuality = CombatSearchCoordinator.CapturePortfolioQuality(_root, _policy, candidate);
    }

    private void Project(SolverResult result)
    {
        if (result.ReusedFromTurn != null || Entry.IsPreCombatWorker || !SolverSettings.Current.EnableNextBattlePreview || _token.IsCancellationRequested
            || !_origin.IsCompletedSuccessfully || _origin.Result is not { } origin
            || result.CompleteVictoryCost is not { } cost) return;
        lock (_publication)
        {
            if (_lastProjected is { } incumbent && incumbent.CompareTo(cost) <= 0) return;
            _lastProjected = cost;
        }
        _ = Task.Run(() =>
        {
            try { NextBattleCoordinator.OfferCombat(origin, result, _token); }
            catch (Exception error) when (error is not (OutOfMemoryException or AccessViolationException))
            {
                Entry.Logger.Warn($"[CombatSolver/Preview] offer_failed generation={origin.Generation} error={error.GetType().Name}");
            }
        });
    }

    // Called on the game thread after the initial result has been displayed. The callback
    // rechecks the native decision surface before changing the displayed and executable plan.
    internal static void Start(string? scope, SolverResult result, Func<SolverResult, bool> publish)
    {
        if (Entry.IsPreCombatWorker || Volatile.Read(ref _active) is not { } session || session._cache.VictoryScope != scope || session._begun)
            return;
        session.CompleteAnalysis(result);
        session._begun = true;
        // A progress seed can hold the entire foreground search tree through its materializer.
        session._policy = session._policy with { Interaction = null, ReplayWork = null, RequestWorkTotals = null,
            PrimaryIncumbents = null, PrimaryIlsNodeLimit = null, ForegroundWindow = null };
        var window = session._window;
        long now = window.ElapsedMs;
        window.FinishPrimary(now); // cache hit or exact continuation, no primary worker
        if (result.CompleteVictoryCost.HasValue && window.LastImprovement < 0) window.Improved(now);
        window.Automatic = SolverController.FullAutoEnabled;
        session._retained = result;
        session._publish = publish;
        session._refinementStarted = Stopwatch.GetTimestamp();
        session._remainingNodes = session._policy.Profile.MaxExpandedNodes -
            (result.WasRestoredFromCache || result.ReusedFromTurn != null
                ? 0 : result.TotalExpandedNodes + result.UnreportedWorkerNodeQuota);
        session.Schedule();
    }

    // All automatic dispatch and retirement run on the game thread, after the
    // dispatcher has consumed the queued publications. Manual takeover bypasses this gate.
    internal static bool DeferAutomatic(SolverResult result, Action resume)
    {
        if (_active is not { _begun: true } session || !ReferenceEquals(session._retained, result)
            || session._window.Quick || result.ResultScope != SolverResultScope.SearchCompletion) return false;
        session._window.Automatic = true;
        if (session.RemainingWait() == 0)
        {
            if (result.CompleteVictoryCost.HasValue) return false;
            SolverController.PauseUnverifiedAutomatic();
            return true;
        }
        session._automatic = resume;
        session._displayedSeconds = (session.RemainingWait() + 999) / 1000;
        SolverOverlay.RefreshControls();
        return true;
    }

    private int RemainingWait()
    {
        long now = _window.ElapsedMs;
        bool available = _workAvailable && SolverSettings.Current.BackgroundMode != BackgroundSearchMode.Off;
        bool optimal = _retained is { ReusedFromTurn: null } current && WinCost.PolicyOptimal(current.CompleteVictoryCost);
        return _window.AutomaticWaitMs(now, available, optimal);
    }

    internal static void CancelAutomatic()
    {
        if (_active is not { } session) return;
        session._window.Automatic = false;
        session._automatic = null;
    }

    internal static void TickAutomatic()
    {
        if (_active is not { _automatic: { } resume } session) return;
        if (!SolverController.FullAutoEnabled)
        {
            CancelAutomatic();
            return;
        }
        int seconds = (session.RemainingWait() + 999) / 1000;
        if (seconds > 0)
        {
            if (seconds != session._displayedSeconds)
            {
                session._displayedSeconds = seconds;
                SolverOverlay.RefreshControls();
            }
            return;
        }
        session._automatic = null; // consume before the callback can submit any input
        if (!session._window.Quick && session._retained?.CompleteVictoryCost == null)
            SolverController.PauseUnverifiedAutomatic();
        else resume();
    }

    private void Schedule()
    {
        var previous = _loop;
        var previousStop = _runStop;
        previousStop?.Cancel();
        _workAvailable = true;
        _runStop = CancellationTokenSource.CreateLinkedTokenSource(_token);
        var runToken = _runStop.Token;
        // The previous slice may still own a simulator or child process. Never overlap generations.
        _loop = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            previousStop?.Dispose();
            if (!runToken.IsCancellationRequested) await RunAsync(_retained!, _publish!, runToken).ConfigureAwait(false);
        });
        _ = _loop.ContinueWith(completed => SolverDispatcher.Post(() =>
        {
            if (!ReferenceEquals(_active, this) || !ReferenceEquals(_loop, completed)) return;
            _workAvailable = false;
            SolverOverlay.RefreshControls();
        }), TaskScheduler.Default);
        SolverOverlay.RefreshControls();
    }

    private async Task RunAsync(SolverResult result, Func<SolverResult, bool> publish, CancellationToken runToken)
    {
        try
        {
            var mode = SolverSettings.Current.BackgroundMode;
            int requestMs = _policy.BudgetOverrideMilliseconds ?? _policy.Profile.SoftTimeBudgetMilliseconds;
            if (mode == BackgroundSearchMode.Off && _window.Automatic) return;
            var origin = mode == BackgroundSearchMode.Off ? await _origin.WaitAsync(runToken).ConfigureAwait(false) : null;
            Project(result);
            if (result.ReusedFromTurn == null && WinCost.PolicyOptimal(result.CompleteVictoryCost))
            {
                _policy.Diagnostics.Info($"[CombatSolver/Background] stop=policy_optimal_reached cost={result.CompleteVictoryCost}");
                return;
            }
            if (_policy.VerifyIncrementalSearch || _policy.MeasurePhasePerformance
                || result.ResultScope != SolverResultScope.SearchCompletion || result.ProvedIlsOptimum
                || mode == BackgroundSearchMode.Off && (!SolverSettings.Current.EnableNextBattlePreview || origin == null || result.ReusedFromTurn == null)) return;
            double? extraSeconds = mode == BackgroundSearchMode.WhileStateUnchanged
                ? SolverSettings.Current.BackgroundTimeLimitSeconds : null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(runToken);
            double? totalMs = mode == BackgroundSearchMode.RemainingBudget
                ? _window.RemainingBudget(_window.ElapsedMs) : extraSeconds * 1000 - Stopwatch.GetElapsedTime(_refinementStarted).TotalMilliseconds;
            if (totalMs is <= 0) return;
            if (totalMs is { } limit) deadline.CancelAfter(TimeSpan.FromMilliseconds(limit));
            if (mode == BackgroundSearchMode.RemainingBudget && _remainingNodes <= 0) return;
            if (result is { ReusedFromTurn: not null, CompleteVictoryCost: not null })
            {
                while (!deadline.IsCancellationRequested)
                {
                    using var verification = await SearchWorkScheduler.AcquireAsync(SearchWorkKind.RefineCurrentCombat, deadline.Token).ConfigureAwait(false);
                    try
                    {
                        // A suffix is costed from its current root. Already paid HP and bottles
                        // remain in the displayed totals, never in the bound for future work.
                        result = WorkerPortfolio.ReplayContinuation(_root, _names, _damage, _policy, result, verification.Token);
                        _remainingNodes -= result.TotalExpandedNodes;
                        if (_cache.ReadReusable(_root.Forecast) is { CompleteVictoryCost: not null } cached)
                            result = SolverResult.SelectVictory(result, cached);
                        _cache.StoreIfBetter(result, _root, _policy);
                        PublishChecked(result);
                        break;
                    }
                    catch (OperationCanceledException) when (verification.Token.IsCancellationRequested)
                    {
                        _remainingNodes = 0;
                        if (mode == BackgroundSearchMode.RemainingBudget) return;
                    }
                    catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
                    {
                        _policy.Diagnostics.Info($"[CombatSolver/Background] continuation_replay_rejected error={error.GetType().Name}");
                        SolverDispatcher.Post(() =>
                        {
                            if (!ReferenceEquals(_active, this) || runToken.IsCancellationRequested) return;
                            SolverController.RejectRetainedContinuation(_retained);
                            Retire();
                        });
                        return;
                    }
                }
            }
            if (mode == BackgroundSearchMode.Off) return;
            int sliceMs = Math.Min(requestMs, 5000);
            SolverResult bestResult = result;
            WinCost? best = result.CompleteVictoryCost;
            var backoff = new Backoff(_root.StartTurnNumber, result.BattleHpLostSoFar, result.BattlePotionsUsedSoFar);
            bool first = true;

            while (!deadline.IsCancellationRequested && SolverSettings.Current.BackgroundMode == mode)
            {
                if (WinCost.PolicyOptimal(best))
                {
                    _policy.Diagnostics.Info($"[CombatSolver/Background] stop=policy_optimal_reached cost={best}");
                    break;
                }
                bool waiting = _window.Automatic && !_window.Quick;
                if ((waiting || mode == BackgroundSearchMode.RemainingBudget) && _remainingNodes <= 0) break;
                if (waiting && _window.Remaining(_window.ElapsedMs) == 0) break;
                int delayMs = waiting ? 0 : backoff.DelayMs(best, first);
                first = false;
                if (delayMs > 100)
                    _policy.Diagnostics.Info($"[CombatSolver/Background] idle_ms={delayMs} turn={_root.StartTurnNumber}");
                if (delayMs > 0) await Task.Delay(delayMs, deadline.Token).ConfigureAwait(false);
                var lease = await SearchWorkScheduler.AcquireAsync(SearchWorkKind.RefineCurrentCombat, deadline.Token).ConfigureAwait(false);
                try
                {
                    waiting = _window.Automatic && !_window.Quick;
                    long timeLeft = waiting ? _window.Remaining(_window.ElapsedMs)
                        : mode == BackgroundSearchMode.RemainingBudget ? _window.RemainingBudget(_window.ElapsedMs) : long.MaxValue;
                    if (extraSeconds is { } seconds)
                        timeLeft = Math.Min(timeLeft, (long)(seconds * 1000 - Stopwatch.GetElapsedTime(_refinementStarted).TotalMilliseconds));
                    int nodes = waiting || mode == BackgroundSearchMode.RemainingBudget
                        ? (int)Math.Clamp(_remainingNodes, 0, _policy.Profile.MaxExpandedNodes) : _policy.Profile.MaxExpandedNodes;
                    if (timeLeft <= 0 || nodes <= 0) break;
                    int timeMs = (int)Math.Min(timeLeft, sliceMs);
                    var policy = _policy with { MemoryPressureSignal = new(), QuickThinking = _window.Quick,
                        Profile = _policy.Profile with { MaxExpandedNodes = nodes }, BudgetOverrideMilliseconds = timeMs };
                    using var gc = (SearchGcScope)SearchGcPolicy.EnterSearchScope(false, _gcBudgetBytes, policy.MemoryPressureSignal, lease.Token);
                    var before = bestResult;
                    var candidate = WorkerPortfolio.SolveAllocated(_origin, SolverSettings.SearchThreadLimit - 1,
                        _root, _names, _damage, policy, lease.Token, update =>
                        {
                            if (update.CompleteVictoryCost is { } win && (best == null || win.CompareTo(best.Value) < 0 || update.ImprovesHopperEvidence(bestResult))
                                && update.RouteAdoptionSeed is { } seed) Offer(seed.Materialize());
                        }, gc, refining: true);
                    _remainingNodes -= candidate.TotalExpandedNodes + candidate.UnreportedWorkerNodeQuota;
                    Offer(candidate);
                    backoff.Observe(best, candidate.CompleteVictoryCost, !ReferenceEquals(before, bestResult));
                    if (WinCost.PolicyOptimal(best))
                    {
                        _policy.Diagnostics.Info($"[CombatSolver/Background] stop=policy_optimal_reached cost={best}");
                        break;
                    }
                    if (candidate.ProvedIlsOptimum) break;
                    sliceMs = Math.Min(requestMs, sliceMs * 2);
                }
                catch (OperationCanceledException) when (lease.Token.IsCancellationRequested)
                {
                    // In remaining-budget mode an interrupted slice cannot safely refund unknown consumed nodes.
                    _remainingNodes = 0;
                    if (deadline.IsCancellationRequested || mode == BackgroundSearchMode.RemainingBudget) break;
                }
                finally { lease.Dispose(); }
            }

            void Offer(SolverResult candidate)
            {
                if (runToken.IsCancellationRequested || candidate.CompleteVictoryCost is not { } offered) return;
                string field = "first_win";
                bool better = best == null || offered.Compare(best.Value, out field) < 0;
                candidate = better ? candidate.MergeHopperEvidence(bestResult) : bestResult.MergeHopperEvidence(candidate);
                bool enriched = !better && !ReferenceEquals(candidate, bestResult);
                _policy.Diagnostics.Info($"[CombatSolver/Background] offer={(better ? "accepted" : enriched ? "evidence" : "rejected")} " +
                    $"field={(enriched ? "hopper_evidence" : field)} candidate={offered} incumbent={best}");
                if (ReferenceEquals(candidate, bestResult)) return;
                _window.Improved(_window.ElapsedMs);
                bestResult = candidate;
                best = candidate.CompleteVictoryCost;
                if (candidate.ResultScope != SolverResultScope.SearchCompletion)
                    candidate = candidate.ForNewRequest(SolverResultScope.SearchCompletion);
                SetComparisonRoot(candidate);
                _cache.StoreIfBetter(candidate, _root, _policy);
                PublishChecked(candidate);
            }

            void PublishChecked(SolverResult candidate)
            {
                SolverDispatcher.Post(() =>
                {
                    if (!ReferenceEquals(_active, this) || runToken.IsCancellationRequested) return;
                    if (publish(candidate)) { _retained = candidate; Project(candidate); }
                    else Retire();
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not (OutOfMemoryException or AccessViolationException))
        {
            Entry.Logger.Warn($"[CombatSolver/Background] refinement_failed scope={_cache.VictoryScope} error={error}");
        }
    }
}
