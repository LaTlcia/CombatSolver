using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver;

internal sealed record TeamOfferId(string BattleId, ulong Sender, long Sequence);
internal sealed record TeamOfferView(TeamOfferId Id, TeamAdviceEnvelope Advice);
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
    internal static IReadOnlyList<TeamOfferView> PendingOffers { get; private set; } = [];
    internal static bool BetterLocalAvailable => LocalAuto.Enabled && Inbox.ActiveId == null && _localPinChosen &&
        CurrentExecutionSource is { } active && _localRoute is { } best && best.IsAt(_root, _journal?.Position ?? -1) &&
        !ReferenceEquals(active, best) && TeamAdviceSearch.Compare(best.Result, active.Result) < 0;
    internal static bool LocalAutoEnabled => LocalAuto.Enabled;
    internal static string LocalAutoStatus => LocalAuto.Status;
    internal static string? CurrentFingerprint => _root?.Fingerprint;

    private static void UpdateOfferViews()
    {
        PendingOffers = Inbox.Pending.Where(s => s.IsAt(_root, _rootPosition))
            .Select(s => new TeamOfferView(s.Id, s.Peer!.Advice)).ToArray();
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
        if (enabled) PinLocalIfReady();
        else ClearLocalPin();
        RefreshExport();
        _elapsed = 1;
    }

    private static void PinLocalIfReady()
    {
        if (_localPinChosen || Inbox.ActiveId != null || _localRoute == null || !_localRoute.IsAt(_root, _rootPosition)) return;
        _pinnedLocal = _localRoute;
        _localPinChosen = true;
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
            if (LocalAuto.HasUnconfirmedSubmission)
                LocalAuto.Tick(combat, null, _rootPosition, null, false, true, _generation, _journal);
            return;
        }
        if (_needsInitialSearch && _root is { Boundary: null })
        {
            _needsInitialSearch = false;
            if (ActiveResult == null && Inbox.ActiveId == null && _pending == null) Calculate();
        }
        PinLocalIfReady();
        var source = _switchAfterAction == null ? CurrentExecutionSource : null;
        var active = source?.Result;
        if (!ReferenceEquals(active, _policyRoute))
        {
            _policyRoute = active;
            _policyAllows = active == null || TeamPotionPolicy.AllowsResult(CapturePotionDirectives(), active.Actions, active.Terminal);
        }
        bool waiting = _switchAfterAction != null || _root == null || _root.Boundary != null || _continuationStop != null ||
            Inbox.ActiveId == null && (_pending != null || _needsInitialSearch);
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
        _switchAfterAction = null;
        ClearLocalPin();
        LocalAuto.Reset();
        UpdateOfferViews();
    }
}
