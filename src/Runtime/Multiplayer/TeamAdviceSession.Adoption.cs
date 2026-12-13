using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;

namespace CombatSolver;

internal sealed record TeamOfferId(string BattleId, ulong Sender, long Sequence);
internal sealed record TeamOfferView(TeamOfferId Id, TeamAdviceEnvelope Advice, TeamVerifiedRoute? Verified = null);
internal sealed record TeamVerifiedRoute(TeamDecisionRoot Root, long Position, TeamSearchResult Result,
    ReceivedTeamAdvice? Peer, TeamVerifiedRoute? BeforeReady = null)
{
    internal TeamOfferId Id => new(Root.BattleId, Peer!.Sender, Peer.Advice.Sequence);
    internal bool IsAt(TeamDecisionRoot? root, long position) => root is { Boundary: null } &&
        root.BattleId == Root.BattleId && root.Fingerprint == Root.Fingerprint && position == Position;
}

// Only validated, room-member messages enter this book. At most one pending offer per
// remote seat, plus the accepted route which has its own lifetime and continuation.
internal sealed class TeamAdviceInbox
{
    private readonly Dictionary<ulong, TeamVerifiedRoute> _pending = [];
    internal TeamOfferId? ActiveId { get; private set; }
    internal TeamVerifiedRoute? Active { get; private set; }
    internal IEnumerable<TeamVerifiedRoute> Pending => _pending.Values;

    internal void Receive(TeamVerifiedRoute route)
    {
        var id = route.Id;
        if (id != ActiveId) _pending[id.Sender] = route;
    }

    internal bool TryAdopt(TeamOfferId id, TeamDecisionRoot? root, long position)
    {
        if (!_pending.TryGetValue(id.Sender, out var route) || route.Id != id || !route.IsAt(root, position))
            return false;
        _pending.Remove(id.Sender);
        ActiveId = id;
        Active = route;
        return true;
    }

    internal bool TryReject(TeamOfferId id) => _pending.TryGetValue(id.Sender, out var route)
        && route.Id == id && _pending.Remove(id.Sender);

    internal bool Owns(TeamVerifiedRoute route) => ReferenceEquals(Active, route) ||
        _pending.TryGetValue(route.Id.Sender, out var stored) && ReferenceEquals(stored, route);

    internal void Update(TeamVerifiedRoute old, TeamVerifiedRoute? next)
    {
        if (ReferenceEquals(Active, old))
            Active = next; // An expired adopted prefix stays selected until the player chooses another source.
        else if (_pending.TryGetValue(old.Id.Sender, out var stored) && ReferenceEquals(stored, old))
        {
            if (next == null) _pending.Remove(old.Id.Sender);
            else _pending[old.Id.Sender] = next;
        }
    }

    internal void UseLocal() { ActiveId = null; Active = null; }

    internal void Clear()
    {
        UseLocal();
        _pending.Clear();
    }
}

internal static partial class TeamAdviceSession
{
    private static readonly TeamAdviceInbox Inbox = new();
    private static readonly TeamLocalAutoPlay LocalAuto = new();
    private static readonly Dictionary<ulong, ReceivedTeamAdvice> Incoming = [];
    // Pin the local route at the moment execution starts. An ILS improvement on the
    // same snapshot can still update the local recommendation without redirecting native input.
    private static TeamVerifiedRoute? _pinnedLocal;
    private static bool _localPinChosen;
    private static long _generation;
    private static bool _needsInitialSearch;
    private static TeamOfferId? _switchAfterAction;
    private static TeamSearchResult? _policyRoute;
    private static bool _policyAllows;
    private static TeamSearchResult? _checkedMinimum;
    private static bool _atMinimum;

    internal static TeamOfferId? ActiveOfferId => Inbox.ActiveId;
    private static TeamVerifiedRoute? CurrentExecutionSource
    {
        get
        {
            var route = Inbox.ActiveId != null ? Inbox.Active : _localPinChosen ? _pinnedLocal : _localRoute;
            return route != null && route.IsAt(_root, _journal?.Position ?? -1) ? route : null;
        }
    }
    internal static TeamSearchResult? ActiveResult => CurrentExecutionSource?.Result;
    internal static TeamVerifiedRoute? DisplayedSource => CurrentExecutionSource;
    internal static IReadOnlyList<TeamOfferView> PendingOffers { get; private set; } = [];
    internal static bool BetterLocalAvailable => LocalAuto.Enabled && Inbox.ActiveId == null && _localPinChosen &&
        CurrentExecutionSource is { } active && _localRoute is { } best && best.IsAt(_root, _journal?.Position ?? -1) &&
        !ReferenceEquals(active, best) && TeamAdviceSearch.Compare(best.Result, active.Result) < 0;
    internal static bool LocalAutoEnabled => LocalAuto.Enabled;
    internal static TeamVerifiedRoute? DisplayedLocal => Inbox.ActiveId == null && !_localPinChosen
        ? CurrentExecutionSource : null;
    internal static bool CanExecuteDisplayedLocal => CanExecuteLocal(DisplayedLocal);
    private static bool CanExecuteLocal(TeamVerifiedRoute? route) => _combat != null && !_restartForPotions &&
        _switchAfterAction == null && !_localPinChosen && Inbox.ActiveId == null && !LocalAuto.HasUnconfirmedSubmission &&
        !LocalAuto.HasBoundChoices && route is { Peer: null, Result.Actions: [var head, ..] } &&
        head.ActorId == LocalContext.GetMe(_combat)?.NetId;
    internal static int LocalWaitSeconds => (LocalWaitMs() + 999) / 1000;
    internal static string LocalAutoStatus => LocalWaitSeconds == 0 || LocalAuto.HasUnconfirmedSubmission
        ? LocalAuto.Status : _checkingNative ? "等待原生复核"
        : TeamSearchSession.AllAliveVictory(_localRoute?.Result) ? "已有胜路，继续降损" : "等待全员存活的胜路";
    internal static string? CurrentFingerprint => _root?.Fingerprint;

    internal static void QuickThinkingChanged(bool quick)
    {
        if (_localWindow != null) _localWindow.Quick = quick;
        _elapsed = 1;
    }

    private static int LocalWaitMs()
    {
        if (!LocalAuto.Enabled || _localPinChosen || Inbox.ActiveId != null || _pending == null ||
            _localWindow is not { Quick: false } window) return 0;
        var route = DisplayedLocal?.Result;
        if (!ReferenceEquals(_checkedMinimum, route))
        {
            _checkedMinimum = route;
            _atMinimum = route != null && TeamSearchSession.PolicyOptimal(route, CapturePotionDirectives());
        }
        return window.AutomaticWaitMs(window.ElapsedMs, available: true, _atMinimum);
    }

    private static void UpdateOfferViews()
    {
        PendingOffers = Inbox.Pending.Where(s => s.IsAt(_root, _rootPosition))
            .Select(s => new TeamOfferView(s.Id, s.Peer!.Advice, s)).ToArray();
        // Compatibility projection for readers of the previous single-offer HUD.
        var latest = PendingOffers.LastOrDefault();
        _received = latest?.Advice;
        _sender = latest?.Id.Sender ?? 0;
        RefreshExport();
    }

    internal static bool TryAdopt(TeamOfferId id, string displayedRoot)
    {
        if (_combat == null || !IsCurrent() || SolverController.SolverDisabled) return false;
        bool displayed = PendingOffers.Any(view => view.Id == id && view.Advice.Root == displayedRoot);
        bool settling = NativeBusy(_combat) || _journal?.Position != _rootPosition;
        RefreshRoot(_combat);
        if (!displayed) return false;
        if (_root?.Fingerprint == displayedRoot && Inbox.TryAdopt(id, _root, _rootPosition))
        {
            SourceAdopted();
            return true;
        }
        // The button and a native action can reach the main thread in the same frame.
        // Finish that action before selecting the verified suffix in the resulting position.
        if (!settling || !Inbox.Pending.Any(route => route.Id == id)) return false;
        _switchAfterAction = id;
        _elapsed = 1;
        return true;
    }

    private static void SourceAdopted()
    {
        EndAutomaticWait();
        _switchAfterAction = null;
        ClearLocalPin();
        _generation++;
        _needsInitialSearch = false;
        _consumedNotice = null;
        _elapsed = 1;
        UpdateOfferViews();
        VerifyAdoptedVictory();
        _status = "已采纳";
        Entry.Logger.Info($"[CombatSolver/TeamAuto] adopted sender={Inbox.ActiveId!.Sender} sequence={Inbox.ActiveId.Sequence} generation={_generation}");
    }

    private static void ResolveRequestedSwitch()
    {
        if (_switchAfterAction is not { } id || _root is not { Boundary: null }) return;
        if (Inbox.TryAdopt(id, _root, _rootPosition)) SourceAdopted();
        else if (_continuationStop == null)
        {
            _switchAfterAction = null;
            SetLocalAutoPlay(false);
            _status = "当前局面未能接回原路线，可重新计算。";
        }
    }

    internal static bool TryReject(TeamOfferId id)
    {
        if (!Inbox.TryReject(id)) return false;
        if (_switchAfterAction == id) _switchAfterAction = null;
        _elapsed = 1;
        UpdateOfferViews();
        if (ActiveResult == null && PendingOffers.Count == 0 && _pending == null && _continuationStop == null)
            _status = _consumedNotice.HasValue ? ConsumedStatus : "";
        return true;
    }

    internal static void UseLocalRoute()
    {
        if (_combat == null || !IsCurrent() || Inbox.ActiveId == null && !_localPinChosen && _switchAfterAction == null) return;
        RefreshRoot(_combat);
        CancelAdoptedProof();
        Inbox.UseLocal();
        _switchAfterAction = null;
        ClearLocalPin();
        _needsInitialSearch = LocalAuto.Enabled && _localRoute == null && _pending == null;
        _generation++;
        _consumedNotice = null;
        _status = "";
        if (LocalAuto.Enabled && _localRoute is { } chosen && chosen.IsAt(_root, _rootPosition))
            Pin(chosen);
        _elapsed = 1;
        RefreshExport();
    }

    internal static void SetLocalAutoPlay(bool enabled)
    {
        if (enabled && (_combat == null || !IsCurrent() || SolverController.SolverDisabled)) return;
        if (enabled == LocalAuto.Enabled) return;
        if (enabled) RefreshRoot(_combat!);
        _needsInitialSearch = enabled && Inbox.ActiveId == null && _localRoute == null && _pending == null;
        LocalAuto.SetEnabled(enabled);
        if (_localWindow != null) _localWindow.Automatic = enabled && Inbox.ActiveId == null;
        if (enabled) PinLocalIfReady();
        else ClearLocalPin();
        RefreshExport();
        _elapsed = 1;
    }

    private static void PinLocalIfReady()
    {
        if (_localPinChosen || Inbox.ActiveId != null || _switchAfterAction != null || _restartForPotions ||
            LocalAuto.HasUnconfirmedSubmission || LocalAuto.HasBoundChoices ||
            _localRoute == null || !_localRoute.IsAt(_root, _journal?.Position ?? -1)
            || LocalWaitMs() > 0) return;
        if (!SolverSettings.Current.QuickThinking && !TeamSearchSession.AllAliveVictory(_localRoute.Result))
        {
            LocalAuto.Pause("尚未找到已核验的胜路");
            if (_localWindow != null) _localWindow.Automatic = false;
            return;
        }
        Pin(_localRoute);
    }

    private static void Pin(TeamVerifiedRoute route, bool explicitSelection = false)
    {
        _pinnedLocal = route;
        _localPinChosen = true;
        EndAutomaticWait(explicitSelection);
    }

    private static void EndAutomaticWait(bool explicitSelection = false)
    {
        bool stop = explicitSelection || _localWindow is { Automatic: true, Quick: false };
        if (_localWindow != null) _localWindow.Automatic = false;
        if (!stop || _pending == null) return;
        // A committed deep request must not turn into an unrestricted idle search.
        _pending.Cancel();
        _pending = null;
        _checkingNative = false;
        _status = "";
    }

    internal static void ExecuteDisplayedLocal(TeamVerifiedRoute displayed)
    {
        if (_combat == null || !IsCurrent() || SolverController.SolverDisabled || !CanExecuteLocal(displayed)) return;
        RefreshRoot(_combat);
        if (!displayed.IsAt(_root, _journal?.Position ?? -1) ||
            !TeamPotionPolicy.AllowsResult(CapturePotionDirectives(), displayed.Result.Actions, displayed.Result.Terminal)) return;
        _generation++;
        _needsInitialSearch = false;
        bool singleStep = !LocalAuto.Enabled;
        Pin(displayed, explicitSelection: true);
        LocalAuto.SetEnabled(true);
        try { TickExecution(_combat); }
        finally
        {
            if (singleStep)
            {
                // Keep any issued request and its selector alive through the receipt.
                LocalAuto.SetEnabled(false);
                ClearLocalPin();
            }
        }
        RefreshExport();
        _elapsed = 1;
    }

    private static void ClearLocalPin()
    {
        _pinnedLocal = null;
        _localPinChosen = false;
    }

    private static void TickExecution(CombatState combat)
    {
        ResolveRequestedSwitch();
        if (!LocalAuto.Enabled)
        {
            // Turning off automation does not cancel an operation already accepted by the game.
            if (LocalAuto.HasOutstandingPlayback)
                LocalAuto.Tick(combat, null, _rootPosition, null, false, true, _generation, _journal);
            return;
        }
        if (_needsInitialSearch && _root is { Boundary: null })
        {
            _needsInitialSearch = false;
            if (ActiveResult == null && Inbox.ActiveId == null && _pending == null) Calculate();
        }
        PinLocalIfReady();
        // A preview can be visible before automatic execution is authorized.
        // Never feed that unpinned route to the native driver, even on this frame.
        var source = _switchAfterAction == null && (Inbox.ActiveId != null || _localPinChosen)
            ? CurrentExecutionSource : null;
        var active = source?.Result;
        if (!ReferenceEquals(active, _policyRoute))
        {
            _policyRoute = active;
            _policyAllows = active == null || TeamPotionPolicy.AllowsResult(CapturePotionDirectives(), active.Actions, active.Terminal);
        }
        bool waiting = source == null && (_switchAfterAction != null || _root == null || _root.Boundary != null ||
            _continuationStop != null || Inbox.ActiveId == null && (_pending != null || _needsInitialSearch ||
                _restartForPotions || LocalAuto.HasUnconfirmedSubmission || LocalAuto.HasBoundChoices));
        LocalAuto.Tick(combat, source?.Root ?? _root, _rootPosition, active, waiting, _policyAllows, _generation, _journal);
        if (!LocalAuto.Enabled) ClearLocalPin();
    }

    private static void ResetAdoption()
    {
        Inbox.Clear();
        Incoming.Clear();
        _generation++;
        _needsInitialSearch = false;
        _policyRoute = null;
        _checkedMinimum = null;
        _atMinimum = false;
        _switchAfterAction = null;
        ClearLocalPin();
        LocalAuto.Reset();
        UpdateOfferViews();
    }
}
