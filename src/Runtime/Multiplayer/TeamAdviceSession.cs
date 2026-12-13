using System.Globalization;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

// Main-thread owner. The task receives only a detached root, never the native combat.
internal static partial class TeamAdviceSession
{
    private static CombatState? _combat;
    private static TeamAdviceTransport? _transport;
    private static TeamDecisionRoot? _root;
    private static TeamSearchResult? _result;
    private static TeamAdviceEnvelope? _received;
    private static ulong _sender;
    private static CancellationTokenSource? _pending;
    private static ThinkingWindow? _localWindow;
    private static bool _checkingNative;
    private static CancellationTokenSource? _shareStop;
    private static string _status = "";
    private static double _elapsed;
    private static long _sequence;
    private static Task<TeamSearchResult?>? _validation;
    private static TeamDecisionRoot? _validationRoot;
    private static long _validationPosition;
    private static CancellationTokenSource? _validationStop;
    private static ReceivedTeamAdvice? _validatingMessage;

    internal static void Tick(NGame host, double delta)
    {
        var manager = CombatManager.Instance;
        CombatState? combat = SolverController.IsMultiplayerSession && manager.IsInProgress
            && !manager.IsEnding ? manager.DebugOnlyGetState() : null;
        if (combat == null)
        {
            if (_combat != null) Reset();
            return;
        }
        if (!ReferenceEquals(_combat, combat))
        {
            Reset();
            _combat = combat;
            if (!SolverController.SolverDisabled) _journal = new TeamActionJournal(combat);
            _transport = TeamAdviceTransport.OpenCurrentRoom();
            if (_transport != null) _transport.SessionFailed += ShareSessionFailed;
            _elapsed = 1;
        }
        _elapsed += delta;
        // Transport/UI keep their cadence. Native events invalidate a decision immediately.
        _journal?.AdvanceTime(delta);
        bool busy = NativeBusy(combat);
        if (_elapsed < 0.25 && !(busy ? _root != null : _journal?.Dirty == true) &&
            (_root == null || _journal?.Position == _rootPosition))
        {
            TickExecution(combat);
            return;
        }
        _elapsed = 0;
        if (SolverController.SolverDisabled)
        {
            TeamAdvicePanel.Update(host, combat, null, "求解器已关闭", null, 0, null, false, []);
            return;
        }
        RefreshRoot(combat);
        if (_root != null && _transport != null)
        {
            foreach (var message in _transport.Poll(_root.BattleId, _root.Fingerprint))
                Incoming[message.Sender] = message;
            ValidateReceived(combat, _root);
        }
        if (_restartForPotions && _root is { Boundary: null }) Calculate();
        TickExecution(combat);
        TeamAdvicePanel.Update(host, combat, _root?.Boundary, _status, _result, _sender, _received,
            _root != null && CanRecalculate, _transport?.Peers ?? []);
    }

    private static void ValidateReceived(CombatState combat, TeamDecisionRoot root)
    {
        if (_validation is { IsCompleted: false }) return;
        if (_validation is { } task)
        {
            if (task.IsCompletedSuccessfully && task.Result is { } result && _validationRoot is { } confirmedRoot &&
                _validationPosition == _rootPosition && _validatingMessage is { } valid &&
                valid.Advice.BattleId == root.BattleId && valid.Advice.Root == root.Fingerprint)
            {
                TeamShareLog.Write($"phase=receive_verified seq={valid.Advice.Sequence} steps={valid.Advice.Actions.Length}");
                Inbox.Receive(new(confirmedRoot, _validationPosition, result, valid));
                UpdateOfferViews();
                if (Inbox.ActiveId == null)
                {
                    _consumedNotice = null;
                    if (_status == ConsumedStatus) _status = "";
                }
            }
            else if (_validatingMessage is { } rejected)
            {
                string reason = _validationStop?.IsCancellationRequested == true ? "timeout_or_cancelled"
                    : _validationPosition != _rootPosition || rejected.Advice.Root != root.Fingerprint ? "root_changed"
                    : "replay_rejected";
                TeamShareLog.Write($"phase=receive_rejected seq={rejected.Advice.Sequence} reason={reason}", true);
            }
            _validationStop?.Dispose();
            _validationStop = null;
            _validation = null;
            _validatingMessage = null;
            _validationRoot = null;
        }
        if (Incoming.Count == 0) return;
        var next = Incoming.First().Value;
        Incoming.Remove(next.Sender);
        var snapshot = root.UsesNativePotions ? CaptureForSimulation(combat) : root;
        if (snapshot == null || snapshot.Fingerprint != root.Fingerprint || snapshot.Boundary != null)
        {
            TeamShareLog.Write($"phase=receive_rejected seq={next.Advice.Sequence} reason=snapshot_unavailable", true);
            return;
        }
        _validatingMessage = next;
        _validationRoot = snapshot;
        _validationPosition = _rootPosition;
        _validationStop = new CancellationTokenSource(TimeSpan.FromMilliseconds(
            SolverSettings.ResolvePerformanceValues(SolverSettings.Current).Profile.SoftTimeBudgetMilliseconds));
        var token = _validationStop.Token;
        _validation = Task.Run(() =>
        {
            try { return VerifyReceived(snapshot.ForkForVerification(), next.Advice, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
            catch (Exception error)
            {
                SolverDispatcher.Post(() => Entry.Logger.Warn($"Team advice replay failed: {error}"));
                return null;
            }
        });
    }

    private static bool NativeBusy(CombatState state)
        => !TeamPendingDecision.IsCurrent(state) && (state.CurrentSide != CombatSide.Player || CombatManager.Instance.EndingPlayerTurnPhaseOne ||
            CombatManager.Instance.EndingPlayerTurnPhaseTwo || _journal?.HasPending == true ||
            RunManager.Instance.ActionExecutor.CurrentlyRunningAction != null);

    private static void RefreshRoot(CombatState state)
    {
        var next = TeamPendingDecision.Current(state) ?? _journal?.Decision(!NativeBusy(state) &&
            RunManager.Instance.ActionExecutor.FinishedExecutingActions().IsCompletedSuccessfully);
        // The last End action is already finished when the engine schedules the enemy
        // side. This brief player-side snapshot has no actor and cannot resume a route.
        if (next is { Pending: null } && next.Seats.All(seat => seat.Ready)) next = null;
        long position = _journal?.Position ?? 0;
        if (_root?.Fingerprint == next?.Fingerprint && _root?.BattleId == next?.BattleId
            && (next == null || _rootPosition == position)) return;
        if (next != null)
        {
            if (_localRoute?.Root.BattleId != next.BattleId) _localRoute = null;
            if (_root != null && _root.BattleId != next.BattleId) ResetAdoption();
        }
        bool hadRoute = _localRoute != null || _pinnedLocal != null || Inbox.Active != null || Inbox.Pending.Any();
        // The last collective End can settle before the next hand has finished drawing.
        // Those additional root changes do not represent another manual action.
        if (_consumedNotice is { } notice && (position != notice.Position ||
            next != null && next.BattleId != notice.Battle)) _consumedNotice = null;
        ClearSearch(keepRoutes: true);
        _root = next;
        _rootPosition = position;
        UpdateOfferViews();
        _status = _consumedNotice.HasValue ? ConsumedStatus : hadRoute ? "等待团队行动结算" : "";
        // An open selector is still part of the in-flight transaction. Resume only
        // after its receipt, from the stable Play root verified by the suffix replay.
        if (hadRoute && next is { Boundary: null, Pending: null }) ResumeRoutes(state, next);
    }

    private static TeamDecisionRoot? CaptureForSimulation(CombatState combat)
    {
        if (_root?.Pending != null)
            return TeamPendingDecision.IsCurrent(combat) && _journal?.Position == _rootPosition &&
                TeamPendingDecision.Verify(combat, _root) ? _root : null;
        if (_root == null || _journal == null || _journal.Dirty || _rootPosition != _journal.Position ||
            NativeBusy(combat)) return null;
        try { return _root = _root.Freeze(combat); }
        catch (Exception error)
        {
            _status = "无法建立团队战斗快照，详见本地日志。";
            Entry.Logger.Error($"Team combat snapshot failed: {error}");
            return null;
        }
    }

    internal static void SolverSwitchChanged()
    {
        if (SolverController.SolverDisabled)
        {
            ClearSearch();
            _journal?.Dispose();
            _journal = null;
        }
        else if (_combat != null) _journal ??= new TeamActionJournal(_combat);
        _elapsed = 1;
        _status = "";
    }

    internal static bool IsSearching => _pending != null || _continuationStop != null;
    private static bool CanRecalculate => !SolverController.SolverDisabled && _root is { Boundary: null };

    internal static void HopperPolicyChanged()
    {
        bool wasSearching = _pending != null || _result != null;
        Stop();
        ClearLocalPin();
        _result = null;
        _localRoute = null;
        _policyRoute = null;
        RefreshExport();
        if (wasSearching) Calculate();
    }

    internal static void Stop()
    {
        if (LocalAuto.Enabled && !_localPinChosen && Inbox.ActiveId == null) SetLocalAutoPlay(false);
        _consumedNotice = null;
        _restartForPotions = false;
        _pending?.Cancel();
        _pending = null;
        _localWindow = null;
        _checkingNative = false;
        CancelContinuation();
        _status = "计算已停止";
    }

    internal static void Calculate()
    {
        if (SolverController.SolverDisabled || _combat == null || !IsCurrent()) return;
        RefreshRoot(_combat);
        var root = _root;
        if (root == null || !CanRecalculate || root.Boundary != null) return;
        root = CaptureForSimulation(_combat);
        if (root == null || root.Fingerprint != _root!.Fingerprint) return;
        if (root.Boundary != null)
        {
            _status = root.Boundary;
            if (_result is not { Members.Length: > 0 }) _result = new([], [], root.Boundary, false, false, 0);
            return;
        }
        var settings = SolverSettings.Current;
        var profile = SolverSettings.ResolvePerformanceValues(settings).Profile;
        var window = new ThinkingWindow(profile.SoftTimeBudgetMilliseconds, settings.QuickThinking, team: true)
        {
            Automatic = LocalAuto.Enabled && Inbox.ActiveId == null && !_localPinChosen
        };
        _localWindow = window;
        _checkingNative = false;
        var archive = TeamWorkerPortfolio.CaptureAsync(_combat, root);
        _restartForPotions = false;
        _pending?.Cancel();
        var retained = _result;
        var source = new CancellationTokenSource();
        _pending = source;
        _consumedNotice = null;
        var token = source.Token;
        var options = SolverSettings.ResolveTeamSearchOptions(settings) with { PotionDirectives = CapturePotionDirectives() };
        long position = _rootPosition;
        FullSearchStarts++;
        _status = "正在计算团队路线";
        _ = Task.Run(async () =>
        {
            string finalStatus = "";
            try
            {
                var checkRoot = root.ForkForVerification();
                await TeamSearchSession.RunPreparedAsync(root, checkRoot, archive, profile, options, retained,
                    result => SolverDispatcher.Post(() =>
                    {
                        if (_pending == source && IsCurrent() && _root?.Fingerprint == root.Fingerprint &&
                            _journal?.Position == position)
                            RetainLocal(root, position, result);
                    }),
                    () => SolverDispatcher.Post(() =>
                    {
                        if (_pending != source) return;
                        _status = "后台优化团队路线";
                    }), token, thinking: window, verifying: active => SolverDispatcher.Post(() =>
                    {
                        if (_pending == source) _checkingNative = active;
                    }));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                finalStatus = "计算失败，详见本地日志。";
                SolverDispatcher.Post(() => Entry.Logger.Error($"Team advice search failed: {error}"));
            }
            finally
            {
                SolverDispatcher.Post(() =>
                {
                    if (_pending == source) { _pending = null; _checkingNative = false; _status = finalStatus; }
                    source.Dispose();
                });
            }
        });
    }

    // Publish one immutable generation to external readers; the route source and verdict move together.
    private sealed record TeamExport(string? Root, string Scope, string Verdict, string? Proof, string? Boundary, TeamCombatExit[] Exits,
        int CandidatesSubmitted = 0)
    {
        public int ProtocolVersion => 1;
        public Guid GameModuleId => typeof(CombatState).Module.ModuleVersionId;
        public Guid SolverModuleId => typeof(TeamAdviceSession).Module.ModuleVersionId;
        public TeamPotionDirective[] PotionDirectives { get; init; } = [];
        public int CandidateLimit => TeamExitCandidates.Limit;
        public bool CandidateLimitReached => CandidatesSubmitted >= CandidateLimit;
    }
    private static readonly TeamExport EmptyExport = new(null, "local-team-combat", "Unknown", null, null, []);
    private static TeamExport _export = EmptyExport;
    internal static byte[] ExportNativeExits() => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Volatile.Read(ref _export));

    private static void RefreshExport()
    {
        var root = _root?.Fingerprint;
        var source = CurrentExecutionSource;
        bool peer = Inbox.ActiveId != null;
        var active = source?.Result ?? (peer || _localPinChosen ? null : _result);
        if (root == null || active == null)
        {
            Volatile.Write(ref _export, root == null ? EmptyExport : EmptyExport with { Root = root, Scope = peer ? "adopted-team-route" : "local-team-combat" });
            return;
        }
        var directives = CapturePotionDirectives();
        var exits = active.NativeExits.Where(e => e.Root == root &&
            (!peer || TeamPotionSearch.SameRoute(e.Actions, active.Actions)) &&
            TeamPotionPolicy.AllowsResult(directives, e.Actions, true)).ToArray();
        var verdict = exits.Length > 0 ? Api.CombatVerdict.Winnable : !peer && active.Verdict == Api.CombatVerdict.ProvenUnwinnable
            ? active.Verdict : Api.CombatVerdict.Unknown;
        Volatile.Write(ref _export, new(root, peer ? "adopted-team-route" : "local-team-combat",
            verdict.ToString(), verdict == Api.CombatVerdict.Unknown ? null : active.Proof, verdict == Api.CombatVerdict.Unknown ? active.NativeVerificationBoundary ?? active.Boundary : null,
            exits, active.NativeCandidatesSubmitted) { PotionDirectives = directives });
    }

    private static void Retain(TeamSearchResult result)
    {
        if (result.Verdict == Api.CombatVerdict.ProvenUnwinnable || _result == null || TeamAdviceSearch.Compare(result, _result) < 0
            || _result.Actions.SequenceEqual(result.Actions) && TeamAdviceSearch.Compare(result, _result) == 0)
            _result = result;
    }

    // Treat peer estimates as suggestions. Only show known actors, holdings and legal target kinds.
    private static TeamSearchResult? VerifyReceived(TeamDecisionRoot root, TeamAdviceEnvelope advice, CancellationToken cancellation)
    {
        if (root.Boundary != null) return null;
        if (!TeamAdviceProtocol.Accepts(root, advice)) return null;
        List<TeamAction> actions = [];
        foreach (var a in advice.Actions)
        {
            uint? target = null;
            if (a.Target.Length != 0)
            {
                if (!uint.TryParse(a.Target, CultureInfo.InvariantCulture, out uint id)) return null;
                target = id;
            }
            string? kind = a.Kind switch { "UsePotion" => "Potion", "PlayCard" => "Card", "EndTurn" => "End", "Choice" => "Choice", _ => null };
            if (kind == null) return null;
            actions.Add(new(a.Actor, kind, a.Item, target, a.Slot, a.Choices));
        }
        HopperTheftForecast? hopper = null;
        var moves = actions.ToArray();
        var plans = new TeamChoiceTokens(root.Fingerprint);
        if (!TeamPotionSearch.TryReplayDetailed(root, moves, out var outcomes, out bool won,
            out bool terminal, cancellation, f => hopper = f, plans) || advice.Won != won || advice.Terminal != terminal) return null;
        if (advice.Receipt?.After != plans.SettledPrompt) return null;
        bool costsMatch = advice.Costs.Length == outcomes.Length && advice.Costs.All(c => outcomes.Any(o =>
            o.PlayerId == c.Player && o.HpLost == c.HpLoss && o.DirectKillHpLost == c.DirectKillHpLost && o.HpAfter == c.HpAfter &&
            o.PotionsUsed.SequenceEqual(c.Potions)));
        var allowance = hopper != null ? SolverSettings.ResolveTeamSearchOptions(SolverSettings.Current).HopperRecoveryHpAllowance : null;
        return costsMatch ? new(moves, outcomes, null, false, won, 0) { PreparedChoices = plans, Terminal = terminal, HopperForecast = hopper,
            HopperRoot = allowance.HasValue ? root.Fingerprint : null,
            HopperAllowance = allowance, HopperRoutes = TeamHopperRoutes.FromRoute(outcomes, hopper, allowance, moves, won) } : null;
    }

    private static bool IsCurrent()
        => SolverController.IsMultiplayerSession && CombatManager.Instance.IsInProgress
           && ReferenceEquals(_combat, CombatManager.Instance.DebugOnlyGetState());

    private static void ClearSearch(bool keepRoutes = false)
    {
        CancelAdoptedProof();
        CancelContinuation();
        if (!keepRoutes) { _localRoute = null; _consumedNotice = null; ResetAdoption(); }
        _pending?.Cancel();
        CancelShare("root_changed", "发送已取消，战斗状态已改变");
        _restartForPotions = false;
        _pending = null;
        _localWindow = null;
        _checkingNative = false;
        _result = null;
        _received = null;
        if (_validationStop is { } validating)
        {
            if (_validatingMessage != null)
                TeamShareLog.Write($"phase=receive_cancelled seq={_validatingMessage.Advice.Sequence} reason=position_retired");
            validating.Cancel();
            if (_validation != null)
                _ = _validation.ContinueWith(_ => validating.Dispose(), TaskScheduler.Default);
            else validating.Dispose();
        }
        _validationStop = null;
        _validation = null;
        _validatingMessage = null;
        _validationRoot = null;
        Incoming.Clear();
        _root = null;
        Volatile.Write(ref _export, EmptyExport);
    }

    internal static void Reset()
    {
        if (_combat != null) TeamPendingDecision.Retire(_combat);
        ClearSearch();
        _journal?.Dispose();
        _journal = null;
        _transport?.Dispose();
        _transport = null;
        _combat = null;
        _potions.Clear();
        _status = "";
        LastShareNotice = null;
        TeamAdvicePanel.Close();
    }
}
