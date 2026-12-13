namespace CombatSolver;

internal enum SearchTakeoverKind
{
    ApplyCurrentTurn,
    AdoptRoute,
}

internal sealed record SearchTakeoverRequest(
    SearchTakeoverKind Kind,
    SolverRouteAdoptionSeed? RouteAdoptionSeed = null,
    bool StopAfterResult = false);

internal sealed class SolverRouteAdoptionSeed(
    int candidateVersion,
    IReadOnlyList<PlanAction> actions,
    Func<SolverResult> materialize)
{
    private readonly Lazy<SolverResult> _materialized = new(
        materialize,
        LazyThreadSafetyMode.ExecutionAndPublication);

    public int CandidateVersion { get; } = candidateVersion;
    public IReadOnlyList<PlanAction> Actions { get; } = actions;

    public SolverResult Materialize()
        => _materialized.Value;
}

internal sealed class SearchInteractionState
{
    private readonly object _gate = new();
    private int _acceptingTakeover = 1;
    private SearchTakeoverRequest? _takeoverRequest;
    private CancellationTokenSource _takeover = new();
    private SolverResult? _previousVictory;
    private SolverProgress? _bestVictoryProgress;

    public SearchProgressDisplayState ProgressDisplay { get; } = new();
    public SolverProgress? Progress;
    public SolverProgress? RenderedProgress { get; private set; }
    public SolverRouteAdoptionSeed? RenderedRouteAdoptionSeed { get; set; }
    public SolverResult? StoppedResult { get; private set; }
    public LiveCombatStamp? StoppedStamp { get; private set; }

    public SearchTakeoverRequest? CurrentTakeoverRequest
        => Volatile.Read(ref _takeoverRequest);
    // Auxiliary search owns no UI result. Stop it at the click, even while
    // the primary is materializing a route or has already left its ILS loop.
    internal CancellationToken TakeoverToken => Volatile.Read(ref _takeover).Token;
    public bool CanAcceptTakeover
        => Volatile.Read(ref _acceptingTakeover) != 0;
    public bool IsApplyingCurrentTurn
        => CurrentTakeoverRequest?.Kind == SearchTakeoverKind.ApplyCurrentTurn;
    public bool IsAdoptingRoute
        => CurrentTakeoverRequest?.Kind == SearchTakeoverKind.AdoptRoute;
    public bool StopRequested
        => CurrentTakeoverRequest?.StopAfterResult == true;

    // All publications occur on the search worker (or before that worker is started).
    public void OfferPreviousVictory(SolverResult? result, CombatRootSnapshot root, SearchPolicySnapshot policy)
    {
        if (result?.CompleteVictoryCost == null) return;
        if (_previousVictory != null)
        {
            result = SolverResult.SelectVictory(result, _previousVictory);
            if (ReferenceEquals(result, _previousVictory)) return;
        }
        _previousVictory = result;
        const int version = -1; // A retained plan precedes this worker's candidate versions.
        var seed = new SolverRouteAdoptionSeed(version, result.BestNode.Actions,
            () => result.ForNewRequest(SolverResultScope.RouteAdoption));
        PublishProgress(new SolverProgress(result.StartTurnNumber, result.StartTurnNumber,
            0, 0, 0, 0, policy.Profile.MaxExpandedNodes, 0, 0, 0, "正在搜索",
            CombatSearchCoordinator.CapturePortfolioQuality(root, policy, result),
            SolverCurrentTurnPreview.FromResult(result, version),
            SolverSpeculativeRoutePreview.FromResult(result, version), seed,
            policy.BudgetOverrideMilliseconds ?? policy.Profile.SoftTimeBudgetMilliseconds));
    }

    public void PublishProgress(SolverProgress progress)
    {
        lock (_gate)
        {
            if (!CanAcceptTakeover || _takeoverRequest != null ||
                progress.Generation.CanBeCanceled && progress.Generation != _takeover.Token) return;
            PublishUnpinned(progress);
        }
    }

    private void PublishUnpinned(SolverProgress progress)
    {
        progress = RetainVictory(_bestVictoryProgress, progress);
        if (progress.CompleteVictoryCost.HasValue) _bestVictoryProgress = progress;
        Volatile.Write(ref Progress, progress);
    }

    // The portfolio and the UI both retain a route, but only the UI can have
    // a cached incumbent from a previous request. Never reuse its counters.
    internal static SolverProgress RetainVictory(SolverProgress? incumbent, SolverProgress progress)
    {
        if (incumbent?.CompleteVictoryCost is not { } a ||
            ReferenceEquals(incumbent.SpeculativeRoutePreview, progress.SpeculativeRoutePreview)
            && ReferenceEquals(incumbent.RouteAdoptionSeed, progress.RouteAdoptionSeed)
            && ReferenceEquals(incumbent.CurrentBestResult, progress.CurrentBestResult)) return progress;
        if (progress.CompleteVictoryCost is { } b)
        {
            bool retain = a.CompareTo(b) <= 0;
            var selected = retain ? incumbent : progress;
            var other = retain ? progress : incumbent;
            var preferred = selected.SpeculativeRoutePreview!;
            var second = other.SpeculativeRoutePreview!;
            if (SolverResult.ImprovesHopperLoss(second.HopperRecoveryLoss, preferred.HopperRecoveryLoss)
                || SolverResult.ImprovesHopperLoss(second.HopperEscapeLoss, preferred.HopperEscapeLoss))
            {
                var best = selected.RouteAdoptionSeed!;
                var extra = other.RouteAdoptionSeed!;
                // Materialization is lazy, so retaining the union costs no action replay on the publication thread.
                var preview = preferred with
                {
                    HopperRecoveryLoss = Lower(preferred.HopperRecoveryLoss, second.HopperRecoveryLoss),
                    HopperEscapeLoss = Lower(preferred.HopperEscapeLoss, second.HopperEscapeLoss),
                };
                return progress with { CurrentBestResult = selected.CurrentBestResult,
                    CurrentTurnPreview = selected.CurrentTurnPreview, SpeculativeRoutePreview = preview,
                    RouteAdoptionSeed = new(best.CandidateVersion, best.Actions, () => best.Materialize().MergeHopperEvidence(extra.Materialize())) };
            }
            if (!retain) return progress;
        }
        static int? Lower(int? a, int? b) => SolverResult.ImprovesHopperLoss(b, a) ? b : a;
        return progress with { CurrentBestResult = incumbent.CurrentBestResult,
            CurrentTurnPreview = incumbent.CurrentTurnPreview,
            SpeculativeRoutePreview = incumbent.SpeculativeRoutePreview,
            RouteAdoptionSeed = incumbent.RouteAdoptionSeed };
    }

    public bool TryCreateDisplayProgress(long now, out SolverProgress displayProgress)
    {
        SolverProgress? progress = Volatile.Read(ref Progress);
        if (progress == null || ReferenceEquals(progress, RenderedProgress)
            || !ProgressDisplay.TryCreate(progress, now, out displayProgress))
        {
            displayProgress = null!;
            return false;
        }
        RenderedProgress = displayProgress;
        return true;
    }

    public void ResetForSearch()
    {
        CancellationTokenSource previous;
        lock (_gate)
        {
            previous = _takeover;
            Volatile.Write(ref _takeover, new());
            Volatile.Write(ref _takeoverRequest, null);
            Volatile.Write(ref _acceptingTakeover, 1);
            _previousVictory = null;
            _bestVictoryProgress = null;
            Progress = null;
        }
        previous.Cancel();
        RenderedProgress = null;
        RenderedRouteAdoptionSeed = null;
        StoppedResult = null;
        StoppedStamp = null;
        ProgressDisplay.Restart(Environment.TickCount64);
    }

    public SolverRouteAdoptionSeed? SeedForStop =>
        RenderedRouteAdoptionSeed ?? (Volatile.Read(ref Progress) is { CompleteVictoryCost: not null } winning
            ? winning.RouteAdoptionSeed : null);

    public bool ShowingVictory => RenderedRouteAdoptionSeed != null && RenderedProgress?.CompleteVictoryCost != null;
    public bool HasTurnToApply => ShowingVictory || Volatile.Read(ref Progress)?.CurrentTurnPreview != null;

    public bool RequestDisplayedTurn()
        => ShowingVictory && RenderedRouteAdoptionSeed is { } seed
            ? RequestAdoptRoute(seed)
            : RequestApplyCurrentTurn();

    public bool RequestApplyCurrentTurn()
        => RequestTakeover(new SearchTakeoverRequest(SearchTakeoverKind.ApplyCurrentTurn));

    public bool RequestAdoptRoute(SolverRouteAdoptionSeed seed, bool stopAfterResult = false)
        => RequestTakeover(new SearchTakeoverRequest(
            SearchTakeoverKind.AdoptRoute,
            seed,
            stopAfterResult));

    private bool RequestTakeover(SearchTakeoverRequest request)
    {
        CancellationTokenSource taken;
        lock (_gate)
        {
            if (!CanAcceptTakeover || _takeoverRequest != null)
                return false;
            Volatile.Write(ref _takeoverRequest, request);
            taken = _takeover;
        }
        taken.Cancel();
        return true;
    }

    public SolverResult FinalizeWorkerResult(SolverResult result)
    {
        lock (_gate)
        {
            Volatile.Write(ref _acceptingTakeover, 0);
            SearchTakeoverRequest? request = CurrentTakeoverRequest;
            if (request?.Kind == SearchTakeoverKind.AdoptRoute
                && request.RouteAdoptionSeed != null
                && result.ResultScope != SolverResultScope.RouteAdoption)
            {
                return request.RouteAdoptionSeed.Materialize().ForNewRequest(SolverResultScope.RouteAdoption, result);
            }
            if (request == null && result.ResultScope == SolverResultScope.SearchCompletion
                && _previousVictory?.CompleteVictoryCost is { } previous
                && (result.CompleteVictoryCost is not { } fresh || previous.CompareTo(fresh) < 0))
                return _previousVictory.MergeHopperEvidence(result).ForNewRequest(SolverResultScope.SearchCompletion, result);
            return result.MergeHopperEvidence(_previousVictory);
        }
    }

    public void PreserveStoppedResult(SolverResult result, LiveCombatStamp stamp)
    {
        StoppedResult = result;
        StoppedStamp = stamp;
    }

    public SolverResult? TakeStoppedResult(LiveCombatStamp currentStamp)
    {
        SolverResult? result = StoppedStamp == currentStamp ? StoppedResult : null;
        StoppedResult = null;
        StoppedStamp = null;
        return result;
    }

    // Worker completion and UI takeover completion are separate boundaries. Setup keeps its
    // native choice session alive after a result, so it must retire the request explicitly.
    public SearchTakeoverRequest? CompleteTakeover()
    {
        lock (_gate)
        {
            SearchTakeoverRequest? completed = _takeoverRequest;
            Volatile.Write(ref _takeoverRequest, null);
            Volatile.Write(ref _acceptingTakeover, 0);
            RenderedRouteAdoptionSeed = null;
            return completed;
        }
    }
}

internal sealed record SolverInterimResult(
    bool Won,
    int OutstandingStolenResource,
    int ProjectedBattleHpLost,
    int StrategicHpDeficit,
    int PotionStrategicCost,
    int ProjectedBattlePotionCount,
    int EnemyHp,
    double Score,
    int? CombatEndedTurn = null)
{
    public SolverTheftPolicy? TheftPolicy { get; init; }
    public bool ForfeitsEncounterGold { get; init; }
    public bool Survives { get; init; }
    public int DeathSaveUseCount { get; init; }
    public int GrowthHpCredit { get; init; }
    public int GrowthRewardCount { get; init; }
}

internal sealed record SolverFrontierTurn(
    int Turn,
    IReadOnlyList<PlanAction> Actions,
    int HpLost,
    int HpRecovered,
    int EnemyHpLost,
    int EnergyLeft,
    bool CombatEnded)
{
    public IReadOnlyList<PlanCardChoice> TurnStartChoices { get; init; } = [];

    public static IReadOnlyList<PlanCardChoice> ChoicesForTurn(
        int turn,
        int startTurn,
        IReadOnlyList<PlanCardChoice> setupChoices,
        IReadOnlyList<PlanAction> actions)
    {
        IReadOnlyList<PlanCardChoice> preceding = actions
            .FirstOrDefault(action => action.Turn == turn - 1 && action.TurnStartChoices is { Count: > 0 })
            ?.TurnStartChoices ?? [];
        return turn == startTurn
            ? setupChoices.Concat(preceding).ToArray()
            : preceding;
    }

    public static IReadOnlyList<SolverFrontierTurn> FromResult(SolverResult result)
        => result.BestNode.Actions
            .GroupBy(action => action.Turn)
            .OrderBy(group => group.Key)
            .Select(group => new SolverFrontierTurn(
                group.Key,
                group.ToArray(),
                result.HpLostByTurn.GetValueOrDefault(group.Key),
                result.HpRecoveredByTurn.GetValueOrDefault(group.Key),
                result.EnemyHpLostByTurn.GetValueOrDefault(group.Key),
                result.EnergyLeftByTurn.GetValueOrDefault(group.Key),
                result.CombatEndedTurn == group.Key)
            {
                TurnStartChoices = ChoicesForTurn(
                    group.Key,
                    result.StartTurnNumber,
                    result.WasReused ? [] : result.TurnSetupChoices,
                    result.BestNode.Actions),
            })
            .ToArray();
}

internal sealed record SolverCurrentTurnPreview(
    int CandidateVersion,
    int Turn,
    IReadOnlyList<PlanAction> Actions,
    int HpLost,
    int HpRecovered,
    int EnemyHpLost,
    int EnergyLeft,
    bool CombatEnded,
    IReadOnlyList<SolverFrontierTurn>? FrontierTurns = null)
{
    public IReadOnlyList<PlanCardChoice> TurnStartChoices { get; init; } = [];

    public static SolverCurrentTurnPreview FromResult(
        SolverResult result,
        int candidateVersion = 0)
        => new(
            candidateVersion,
            result.StartTurnNumber,
            result.BestNode.Actions
                .Where(action => action.Turn == result.StartTurnNumber)
                .ToArray(),
            result.HpLostByTurn.GetValueOrDefault(result.StartTurnNumber),
            result.HpRecoveredByTurn.GetValueOrDefault(result.StartTurnNumber),
            result.EnemyHpLostByTurn.GetValueOrDefault(result.StartTurnNumber),
            result.EnergyLeftByTurn.GetValueOrDefault(result.StartTurnNumber),
            result.CombatEndedTurn == result.StartTurnNumber,
            SolverFrontierTurn.FromResult(result))
        {
            TurnStartChoices = result.WasReused ? [] : result.TurnSetupChoices,
        };
}

internal sealed record SolverSpeculativeRoutePreview(
    int CandidateVersion,
    int StartTurnNumber,
    int ProjectedBattlePotionCount,
    int ProjectedBattleHpLost,
    bool CombatEnded,
    bool OnlyDeathRoutesFound,
    bool HasRisk,
    IReadOnlyList<SolverFrontierTurn> Turns)
{
    internal VictoryResources? VictoryValue { get; init; }
    internal int? LostCardPenalty { get; init; }
    internal int? HopperRecoveryLoss { get; init; }
    internal int? HopperEscapeLoss { get; init; }

    public static SolverSpeculativeRoutePreview FromResult(
        SolverResult result,
        int candidateVersion = 0)
        => new(
            candidateVersion,
            result.StartTurnNumber,
            result.ProjectedBattlePotionCount,
            result.ProjectedBattleHpLost,
            result.CombatEndedTurn.HasValue,
            result.OnlyDeathRoutesFound,
            result.Snapshot.HasRisk,
            SolverFrontierTurn.FromResult(result))
        {
            VictoryValue = result.VictoryValue,
            LostCardPenalty = result.CompleteVictoryCost?.LostCardPenalty,
            HopperRecoveryLoss = result.HopperRecoveryLoss,
            HopperEscapeLoss = result.HopperEscapeLoss,
        };
}

internal sealed record SolverProgress(
    int StartTurnNumber,
    int CurrentTurnNumber,
    int CompletedTurnLayers,
    int PlayDepth,
    int ExpandedNodes,
    long ReviewedWorldlines,
    int MaxNodes,
    int FrontierNodes,
    int EndedNodes,
    long ElapsedMilliseconds,
    string Phase,
    SolverInterimResult? CurrentBestResult = null,
    SolverCurrentTurnPreview? CurrentTurnPreview = null,
    SolverSpeculativeRoutePreview? SpeculativeRoutePreview = null,
    SolverRouteAdoptionSeed? RouteAdoptionSeed = null,
    int RequestBudgetMilliseconds = 0)
{
    internal CancellationToken Generation { get; init; }
    internal int TransitionCount { get; init; }

    internal bool ImprovesHopperEvidence(SolverResult? previous) =>
        SolverResult.ImprovesHopperLoss(SpeculativeRoutePreview?.HopperRecoveryLoss, previous?.HopperRecoveryLoss)
        || SolverResult.ImprovesHopperLoss(SpeculativeRoutePreview?.HopperEscapeLoss, previous?.HopperEscapeLoss);

    internal WinCost? CompleteVictoryCost =>
        RouteAdoptionSeed != null && CurrentBestResult is { Won: true, Survives: true, CombatEndedTurn: { } turn }
        && SpeculativeRoutePreview is { CombatEnded: true, HasRisk: false, OnlyDeathRoutesFound: false } preview
        && preview.CandidateVersion == RouteAdoptionSeed.CandidateVersion
            ? new WinCost(preview.ProjectedBattleHpLost, turn, preview.ProjectedBattlePotionCount)
                { Resources = preview.VictoryValue, LostCardPenalty = preview.LostCardPenalty } : null;
}
