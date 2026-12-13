using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

// The executor and the observers run on the game thread. A choice may suspend an action
// and allow another seat to act before it resumes, so retain each pending action separately.
internal sealed class TeamActionJournal : IDisposable
{
    private readonly CombatState _combat;
    private readonly ActionExecutor _executor;
    private readonly Dictionary<GameAction, TeamObservedAction> _pending = new();
    private readonly TeamObservedAction[] _history = new TeamObservedAction[256];
    internal bool HasPending => _pending.Count != 0;
    internal long Position { get; private set; }

    private readonly PlayerChoiceSynchronizer _choices;
    private readonly PlayerCombatState[] _players;
    private readonly Creature[] _members;
    private long _generation, _captured = -1;
    private TeamDecisionRoot? _decision;
    private double _age;
    internal bool Dirty => _generation != _captured;
    internal int Captures { get; private set; }

    internal void MarkDirty() => ++_generation;
    private void Changed(CombatState state) { if (ReferenceEquals(state, _combat)) MarkDirty(); }
    private void LifeChanged(Creature member) => MarkDirty();
    private void Ready(Player player, bool undoable) => MarkDirty();
    private void Unready(Player player) => MarkDirty();
    private void Choice(Player player, uint id, NetPlayerChoiceResult result)
    {
        MarkDirty();
        if (TeamPendingDecision.Consume(_combat, player, id) is not { } reply) return;
        _history[Position % _history.Length] = new(reply, null, _combat.RoundNumber);
        Position++;
    }

    internal void AdvanceTime(double delta)
    {
        _age += delta;
        if (_age >= 5 && !Dirty) MarkDirty();
    }

    internal TeamDecisionRoot? Decision(bool stable)
    {
        if (!stable)
        {
            if (!Dirty) MarkDirty();
            return null;
        }
        if (Dirty)
        {
            long generation = _generation;
            _decision = TeamDecisionRoot.Capture(_combat, captureBranch: false);
            _captured = generation;
            _age = 0;
            Captures++;
        }
        return _decision;
    }

    internal bool VerifyBeforeSubmit(TeamDecisionRoot expected, long position)
    {
        if (expected.Pending != null)
            return position == Position && TeamPendingDecision.Verify(_combat, expected);
        var actual = TeamDecisionRoot.Capture(_combat, captureBranch: false);
        if (position == Position && !HasPending && actual.Boundary == null &&
            actual.BattleId == expected.BattleId && actual.Fingerprint == expected.Fingerprint) return true;
        MarkDirty();
        return false;
    }

    internal TeamActionJournal(CombatState combat)
    {
        _combat = combat;
        _executor = RunManager.Instance.ActionExecutor;
        _choices = RunManager.Instance.PlayerChoiceSynchronizer;
        _players = combat.Players.Select(p => p.PlayerCombatState).OfType<PlayerCombatState>().ToArray();
        var manager = CombatManager.Instance;
        _members = combat.Players.Select(p => p.Creature).ToArray();
        foreach (var member in _members)
        {
            member.Died += LifeChanged;
            member.Revived += LifeChanged;
        }
        manager.History.Changed += MarkDirty;
        manager.TurnStarted += Changed;
        manager.TurnEnded += Changed;
        manager.CreaturesChanged += Changed;
        manager.AboutToSwitchToEnemyTurn += Changed;
        manager.PlayerActionsDisabledChanged += Changed;
        manager.PlayerEndedTurn += Ready;
        manager.PlayerUnendedTurn += Unready;
        foreach (var player in _players) player.PlayerTurnPhaseChanged += MarkDirty;
        _choices.PlayerChoiceReceived += Choice;
        _executor.BeforeActionExecuted += Before;
    }

    internal TeamObservedAction[]? Since(long position)
    {
        long length = Position - position;
        if (position < 0 || position > Position || length > _history.Length) return null;
        var result = new TeamObservedAction[(int)length];
        for (int i = 0; i < result.Length; i++)
            result[i] = _history[(position + i) % _history.Length];
        return result;
    }

    private void Before(GameAction action)
    {
        MarkDirty();
        if (_pending.ContainsKey(action)) return;
        TeamAction input;
        uint? physicalCard = null;
        string? generatedCardKey = null;
        switch (action)
        {
            case PlayCardAction play when ReferenceEquals(play.Player.Creature.CombatState, _combat):
                var card = play.NetCombatCard.ToCardModelOrNull();
                var hand = play.Player.PlayerCombatState?.Hand.Cards;
                if (card == null || hand == null) return;
                int slot = -1;
                for (int i = 0; i < hand.Count; i++)
                    if (ReferenceEquals(hand[i], card)) { slot = i; break; }
                if (slot < 0) return;
                var target = play.TargetId ?? (card.TargetType == TargetType.Self ? play.Player.Creature.CombatId : null);
                input = new(play.OwnerId, "Card", card.Id.Entry, target, slot);
                physicalCard = play.NetCombatCard.CombatCardIndex;
                if (card.DeckVersion == null)
                    generatedCardKey = CardChoiceSupport.ChoiceCardKey(card);
                break;
            case UsePotionAction use when use.WasEnqueuedInCombat && ReferenceEquals(use.Player.Creature.CombatState, _combat):
                var potion = use.Player.GetPotionAtSlotIndex((int)use.PotionIndex);
                if (potion == null) return;
                var recipient = use.TargetId ?? (potion.TargetType is TargetType.Self or TargetType.AnyPlayer
                    ? use.Player.Creature.CombatId : null);
                input = new(use.OwnerId, "Potion", potion.Id.Entry, recipient, (int)use.PotionIndex);
                break;
            case EndPlayerTurnAction end when end.ToNetAction() is NetEndPlayerTurnAction endRequest &&
                CanChangeReady(end.OwnerId, endRequest.turnNumber, wasReady: false):
                input = new(end.OwnerId, "End", "", null);
                break;
            case UndoEndPlayerTurnAction undo when undo.ToNetAction() is NetUndoEndPlayerTurnAction undoRequest &&
                CanChangeReady(undo.OwnerId, undoRequest.turnNumber, wasReady: true):
                input = new(undo.OwnerId, "UndoEnd", "", null);
                break;
            default:
                return;
        }

        if (!HasPending) TeamPendingDecision.Before(_combat, input);
        else TeamPendingDecision.Clear();
        _pending.Add(action, new(input, physicalCard, _combat.RoundNumber, generatedCardKey));
        action.BeforeCancelled += Discard;
        action.AfterFinished += Finished;
    }

    // The native executor finishes stale requests normally without changing readiness.
    private bool CanChangeReady(ulong actor, int requestedTurn, bool wasReady)
        => _combat.Players.FirstOrDefault(p => p.NetId == actor) is { } player &&
            player.PlayerCombatState?.TurnNumber == requestedTurn &&
            CombatManager.Instance.IsPlayerReadyToEndTurn(player) == wasReady;

    private void Finished(GameAction action)
    {
        if (_pending.TryGetValue(action, out var receipt) && action.Exception == null &&
            (action is not PlayCardAction card || card.PlayerChoiceContext != null))
        {
            _history[Position % _history.Length] = receipt;
            Position++;
        }
        Discard(action);
    }

    private void Discard(GameAction action)
    {
        MarkDirty();
        _pending.Remove(action);
        action.BeforeCancelled -= Discard;
        action.AfterFinished -= Finished;
    }

    public void Dispose()
    {
        var manager = CombatManager.Instance;
        foreach (var member in _members)
        {
            member.Died -= LifeChanged;
            member.Revived -= LifeChanged;
        }
        manager.History.Changed -= MarkDirty;
        manager.TurnStarted -= Changed;
        manager.TurnEnded -= Changed;
        manager.CreaturesChanged -= Changed;
        manager.AboutToSwitchToEnemyTurn -= Changed;
        manager.PlayerActionsDisabledChanged -= Changed;
        manager.PlayerEndedTurn -= Ready;
        manager.PlayerUnendedTurn -= Unready;
        foreach (var player in _players) player.PlayerTurnPhaseChanged -= MarkDirty;
        _choices.PlayerChoiceReceived -= Choice;
        _executor.BeforeActionExecuted -= Before;
        foreach (var action in _pending.Keys.ToArray()) Discard(action);
    }
}
