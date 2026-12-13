using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

// Capture a physical option's source occurrence before an implicit native choice moves it.
internal readonly record struct TeamChoiceLocation(PileType Pile, int Occurrence)
{
    internal static TeamChoiceLocation? Capture(CardModel option)
    {
        if (!option.IsMutable || option.Pile is not { } pile) return null;
        int occurrence = 0;
        foreach (var card in pile.Cards)
        {
            if (ReferenceEquals(card, option)) return new(pile.Type, occurrence);
            if (card.Id == option.Id && card.CurrentUpgradeLevel == option.CurrentUpgradeLevel) occurrence++;
        }
        return null;
    }
}

// Each client observes all native requests, but only operates its own surface. Waiting for
// a remote command's actual result (including implicit selections) preserves shared RNG order.
internal sealed class TeamNativeChoicePlayback : IDisposable
{
    private readonly CombatState _combat;
    private readonly Player _local;
    private readonly TeamAction _head;
    private readonly CardModel? _card;
    private readonly IReadOnlyList<PlanCardChoice> _plans;
    private readonly ActionExecutor _executor;
    private readonly List<NativeChoiceRequest> _requests = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly int _round, _turn;
    private int _cursor;
    private bool _driving, _finished, _disposed;
    private GameAction? _input;
    private NativeChoiceSurfaceLock? _surface;
    private string? _failure;
    internal bool BindingStarted { get; private set; }
    internal bool HasPending => _cursor < _plans.Count && Failure == null;
    internal string? Failure
    {
        get
        {
            if (_failure == null && BindingStarted && !_driving && _cursor < _plans.Count &&
                _executor.CurrentlyRunningAction == null && _executor.FinishedExecutingActions().IsCompletedSuccessfully &&
                _combat.CurrentSide == CombatSide.Player && _local.PlayerCombatState is { Phase: PlayerTurnPhase.Play } state &&
                (_head.Kind != "End" && _finished || _combat.RoundNumber != _round || state.TurnNumber != _turn))
                _failure = "原生结算未出现预期选牌";
            return _failure;
        }
    }

    internal TeamNativeChoicePlayback(CombatState combat, Player local, TeamAction head, CardModel? card,
        IReadOnlyList<PlanCardChoice> plans)
    {
        _combat = combat;
        _local = local;
        _head = head;
        _card = card;
        _plans = plans;
        _round = combat.RoundNumber;
        _turn = local.PlayerCombatState!.TurnNumber;
        _executor = RunManager.Instance.ActionExecutor;
        _executor.BeforeActionExecuted += BeforeAction;
        NativeChoiceRuntime.TeamObserver = this;
    }

    // Adopt a selector which is already open. The originating action has
    // already been enqueued. Never issue it or its hook for a second time.
    internal bool BindVisible(TeamDecisionRoot expected)
    {
        if (BindingStarted || _head.Kind != "Choice" || !TeamPendingDecision.Verify(_combat, expected) ||
            TeamPendingDecision.Visible(_combat) is not { } prompt || _plans.Count == 0 ||
            prompt.Player.NetId != _head.ActorId || _plans[0].Chooser != _head.ActorId) return false;
        BindingStarted = true;
        foreach (var request in TeamPendingDecision.OpenRequests(_combat)) Enqueue(request);
        return true;
    }

    private void BeforeAction(GameAction action)
    {
        if (BindingStarted && ReferenceEquals(action, _input)) return;
        if (action is not (PlayCardAction or UsePotionAction or EndPlayerTurnAction)) return;
        bool matches = action switch
        {
            EndPlayerTurnAction end => _head.Kind == "End" && end.ToNetAction() is NetEndPlayerTurnAction endRequest &&
                _combat.Players.FirstOrDefault(p => p.NetId == end.OwnerId) is { } actor &&
                actor.PlayerCombatState?.TurnNumber == endRequest.turnNumber &&
                !CombatManager.Instance.IsPlayerReadyToEndTurn(actor) && _combat.Players.Where(p => p.Creature.IsAlive &&
                p.NetId != action.OwnerId && (!CombatManager.Instance.PlayersTakingExtraTurn.Any() ||
                CombatManager.Instance.PlayersTakingExtraTurn.Contains(p))).All(CombatManager.Instance.IsPlayerReadyToEndTurn),
            PlayCardAction play => action.OwnerId == _head.ActorId && _head.Kind == "Card" &&
                ReferenceEquals(_card, play.NetCombatCard.ToCardModelOrNull()) &&
                _head.TargetId == (play.TargetId ?? (_card?.TargetType == TargetType.Self ? play.Player.Creature.CombatId : null)),
            UsePotionAction use => action.OwnerId == _head.ActorId && _head.Kind == "Potion" && _head.Slot == use.PotionIndex &&
                use.Player.GetPotionAtSlotIndex((int)use.PotionIndex) is { } bottle && bottle.Id.Entry == _head.ItemId &&
                _head.TargetId == (use.TargetId ?? (bottle.TargetType is TargetType.Self or TargetType.AnyPlayer
                    ? use.Player.Creature.CombatId : null)),
            _ => false
        };
        if (!matches)
        {
            if (BindingStarted && _cursor < _plans.Count) Fail("选牌期间的实际行动已改变");
            return;
        }
        if (_input != null) _input.AfterFinished -= Finished;
        BindingStarted = true;
        _input = action;
        _input.AfterFinished += Finished;
    }

    private void Finished(GameAction action)
    {
        _finished = true;
        if (action.Exception != null) Fail("原生行动执行失败");
    }

    internal bool Observes(Player owner) => !_disposed && BindingStarted && _failure == null &&
        ReferenceEquals(owner.Creature.CombatState, _combat);

    internal void Enqueue(NativeChoiceRequest request)
    {
        _requests.Add(request);
        if (_driving) return;
        _driving = true;
        _ = DriveAsync(_stop.Token);
    }

    private async Task DriveAsync(CancellationToken token)
    {
        var host = NGame.Instance!;
        async Task Frame()
        {
            token.ThrowIfCancellationRequested();
            await host.ToSignal(host.GetTree(), SceneTree.SignalName.ProcessFrame);
            token.ThrowIfCancellationRequested();
        }
        try
        {
            // Harmony postfix attaches the native command task after the observation returns.
            await Frame();
            while (_requests.Count > 0 && !_disposed)
            {
                if (_failure != null) return;
                var plan = _cursor < _plans.Count ? _plans[_cursor] : null;
                ulong? chooser = plan == null ? null : plan.Chooser ?? _head.ActorId;
                _requests.RemoveAll(r => r is { Options.Count: 0, MaxSelect: 0 } &&
                    !(r.Player.NetId == chooser && plan!.Cards.Count == 0));
                if (_requests.Count == 0) return;
                if (plan == null) throw new InvalidOperationException("Unexpected native selection");
                var request = _requests.FirstOrDefault(r => r.Player.NetId == chooser);
                if (request?.Completion?.IsCompleted != true &&
                    _requests.Any(r => r.Player.NetId != chooser && r.RequiresSurface && r.Completion?.IsCompleted == true))
                    throw new InvalidOperationException("A later chooser already answered");
                if (request == null || request.Completion == null)
                {
                    await Frame();
                    continue;
                }
                _requests.Remove(request);
                if (request.SourceId.Length > 0 && plan.SourceId.Length > 0 && request.SourceId != plan.SourceId)
                    throw new InvalidOperationException("Native choice source differs");
                var selected = Resolve(request, plan);
                bool local = ReferenceEquals(request.Player, _local);
                if (local && request.RequiresSurface && !request.Completion.IsCompleted)
                {
                    using var surface = await NativeChoiceSurface.WaitAndLockAsync(host, request, token);
                    _surface = surface;
                    token.ThrowIfCancellationRequested();
                    if (_failure != null) return;
                    for (int i = 0; i < selected.Length; i++)
                    {
                        var expected = plan.Cards[i];
                        if (CardChoiceSupport.ChoiceCardKey(selected[i]) != expected.StateKey ||
                            plan.SourcePile != PileType.None && TeamChoiceLocation.Capture(selected[i]) !=
                                new TeamChoiceLocation(plan.SourcePile, expected.SourceOccurrence))
                            throw new InvalidOperationException("Displayed selection entity changed");
                    }
                    if (!request.Completion.IsCompleted)
                        await NativeChoiceSurface.SelectAsync(host, surface, request, selected, token);
                    _surface = null;
                }

                // This also validates a manual response from our own player if they clicked first.
                await request.Completion.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                IReadOnlyList<CardModel> actual = request.Completion switch
                {
                    Task<CardModel?> one => one.Result == null ? [] : [one.Result],
                    Task<IEnumerable<CardModel>> many => many.Result.ToArray(),
                    _ => throw new InvalidOperationException("Unsupported native choice result")
                };
                if (!actual.SequenceEqual(selected)) throw new InvalidOperationException("Different native response");
                Entry.Logger.Info($"[CombatSolver/TeamAutoChoice] group={_cursor} owner={chooser} local={local} stage=settled");
                _cursor++;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            _failure = "实际选牌与路线不符，请手动选择";
            Entry.Logger.Warn($"[CombatSolver/TeamAutoChoice] group={_cursor} mismatch={e}");
        }
        finally { _driving = false; }
    }

    private static CardModel[] Resolve(NativeChoiceRequest request, PlanCardChoice plan)
    {
        if (plan.Cards.Count < request.RequiredCount || plan.Cards.Count > request.MaxSelect)
            throw new InvalidOperationException("Unexpected selection size");
        var options = request.ObservedOptions ?? throw new InvalidOperationException("Missing option identities");
        var selected = new List<CardModel>();
        foreach (var expected in plan.Cards)
        {
            int seen = 0;
            int index = -1;
            for (int i = 0; i < options.Count; i++)
            {
                var option = options[i];
                if (option.CardId != expected.CardId || option.UpgradeLevel != expected.UpgradeLevel) continue;
                if (seen++ == expected.OptionOccurrence) { index = i; break; }
            }
            if (index < 0 || options[index].StateKey != expected.StateKey ||
                plan.SourcePile != PileType.None && options[index].Source != new TeamChoiceLocation(plan.SourcePile, expected.SourceOccurrence) ||
                selected.Contains(request.Options[index]))
                throw new InvalidOperationException("Unexpected option identity");
            selected.Add(request.Options[index]);
        }
        return selected.ToArray();
    }

    private void Fail(string reason)
    {
        _failure = reason;
        _stop.Cancel();
        _surface?.Dispose();
        _surface = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (ReferenceEquals(NativeChoiceRuntime.TeamObserver, this)) NativeChoiceRuntime.TeamObserver = null;
        _executor.BeforeActionExecuted -= BeforeAction;
        if (_input != null) _input.AfterFinished -= Finished;
        _stop.Cancel();
        _surface?.Dispose();
        _surface = null;
        _stop.Dispose();
    }
}
