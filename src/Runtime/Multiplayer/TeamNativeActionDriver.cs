using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed class TeamNativeActionDriver
{
    private TeamNativeChoicePlayback? _choices;
    private TeamAction? _armed;
    private TeamDecisionRoot? _prompt;
    private Player? _actor;
    private CardModel? _card;
    private PotionModel? _bottle;

    internal bool HasPendingChoices => _choices?.HasPending == true;
    internal bool BindingStarted => _choices?.BindingStarted == true;
    internal string? ChoiceFailure => _choices?.Failure;

    internal string? Prepare(CombatState combat, Player local, TeamAction action,
        TeamSearchResult route, TeamDecisionRoot verifiedRoot)
    {
        Clear();
        if (!ReferenceEquals(LocalContext.GetMe(combat), local)) return "本机席位已改变";
        _actor = combat.Players.FirstOrDefault(p => p.NetId == action.ActorId);
        if (_actor == null || !_actor.Creature.IsAlive) return "路线行动者无法行动";
        _armed = action;
        if (action.Kind == "Card" && _actor.PlayerCombatState is { } pcs && action.Slot is int slot &&
            slot >= 0 && slot < pcs.Hand.Cards.Count)
            _card = pcs.Hand.Cards[slot];
        if (action.Kind == "Potion" && action.Slot is int index && index >= 0 && index < _actor.PotionSlots.Count)
            _bottle = _actor.GetPotionAtSlotIndex(index);
        if (action.Kind == "Card" && _card?.Id.Entry != action.ItemId ||
            action.Kind == "Potion" && _bottle?.Id.Entry != action.ItemId) return "路线指定的牌或药水已改变";

        if (route.Actions.Length == 0 || !ReferenceEquals(action, route.Actions[0])) return "选牌路线未能核验";
        if (action.Kind == "Choice")
        {
            if (verifiedRoot.Pending is not { } pending || pending.Prompt != action.ItemId ||
                pending.Actor != action.ActorId || route.PreparedChoices?.SettledPrompt == null ||
                TeamChoiceTokens.Head(verifiedRoot, route) is not { Count: > 0 } selected)
                return "选牌路线未能核验";
            _prompt = verifiedRoot;
            _choices = new(combat, local, action, null, selected);
            if (_actor != local && !_choices.BindVisible(verifiedRoot)) return "选牌路线未能核验";
            return null;
        }
        if (!verifiedRoot.MatchesInput(action, _card, _bottle,
            action.TargetId is uint target ? combat.GetCreature(target) : null))
            return "选牌路线未能核验";
        var plans = TeamChoiceTokens.Head(verifiedRoot, route);
        if (plans == null) return "选牌路线未能核验";
        _choices = new(combat, local, action, _card, plans);
        return null;
    }

    internal string? Submit(CombatState combat, Player local, TeamAction action)
    {
        if (action.Kind == "Choice")
            return _prompt != null && ReferenceEquals(local, LocalContext.GetMe(combat)) &&
                ReferenceEquals(_actor, local) && ReferenceEquals(action, _armed) && local.Creature.IsAlive &&
                _choices?.BindVisible(_prompt) == true ? null : "选牌路线未能核验";
        if (!ReferenceEquals(local, LocalContext.GetMe(combat)) || !ReferenceEquals(_actor, local) ||
            action != _armed || action.ActorId != local.NetId || !local.Creature.IsAlive ||
            local.PlayerCombatState is not { Phase: PlayerTurnPhase.Play } pcs ||
            combat.CurrentSide != CombatSide.Player || CombatManager.Instance.IsPlayerReadyToEndTurn(local))
            return "本机当前无法执行这一步";
        var target = action.TargetId is uint id ? combat.GetCreature(id) : null;
        if (action.TargetId.HasValue && target?.IsAlive != true) return "路线指定的目标已改变";
        switch (action.Kind)
        {
            case "Card":
                if (_card == null || action.Slot is not int slot || slot < 0 || slot >= pcs.Hand.Cards.Count ||
                    !ReferenceEquals(_card, pcs.Hand.Cards[slot]))
                    return "路线指定的牌已无法打出";
                // Team actions identify the owner of Self effects for replay and receipts.
                // The native card input represents that same action with no selected creature.
                var cardTarget = _card.TargetType == TargetType.Self && ReferenceEquals(target, local.Creature)
                    ? null : target;
                if (!_card.CanPlayTargeting(cardTarget)) return "路线指定的牌已无法打出";
                return _card.TryManualPlay(cardTarget) ? null : "原生游戏未接受出牌";
            case "Potion":
                if (_bottle == null || action.Slot is not int index ||
                    !ReferenceEquals(_bottle, local.GetPotionAtSlotIndex(index)) ||
                    TeamPotionRules.Capture(_bottle) is not { } rule || local.Creature.CombatId is not uint ownerId ||
                    !TeamPotionRules.CanUse(rule, local.Creature.CurrentHp, ownerId, action.TargetId, target?.CurrentHp ?? 0,
                        target?.IsPlayer == true, target != null && combat.Enemies.Contains(target)) ||
                    !_bottle.IsValidTarget(target)) return "路线指定的药水已无法使用";
                _bottle.EnqueueManualUse(target);
                return null;
            case "End":
                CombatManager.Instance.OnEndedTurnLocally();
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(local, pcs.TurnNumber));
                return null;
            default:
                return "本机无法自动执行此操作";
        }
    }

    internal void Clear()
    {
        _choices?.Dispose();
        _choices = null;
        _armed = null;
        _prompt = null;
        _actor = null;
        _card = null;
        _bottle = null;
    }
}
