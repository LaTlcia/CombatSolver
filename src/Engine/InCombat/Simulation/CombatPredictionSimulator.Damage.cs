using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.ValueProps;
using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Mirrors;
using CombatSolver.Engine.InCombat.Mirrors.Hooks.Damage;

namespace CombatSolver.Engine.InCombat.Simulation;

internal sealed partial class CombatPredictionSimulator
{
    // Convenience overload for non-card Damage with a single target and a DamageVar.
    public IReadOnlyList<DamageResult> Damage(
        Creature target,
        DamageVar damageVar,
        Creature? dealer)
    {
        return DamageSingleTarget(target, damageVar.BaseValue, damageVar.Props, dealer, null, null);
    }

    // Convenience overload for non-card Damage with a single target.
    public IReadOnlyList<DamageResult> Damage(
        Creature target,
        decimal amount,
        ValueProp props,
        Creature? dealer)
    {
        return DamageSingleTarget(target, amount, props, dealer, null, null);
    }

    // Convenience overload for non-card Damage with a DamageVar.
    public IReadOnlyList<DamageResult> Damage(
        IReadOnlyList<Creature> targets,
        DamageVar damageVar,
        Creature? dealer)
    {
        return Damage(targets, damageVar.BaseValue, damageVar.Props, dealer, cardSource: null, cardPlay: null);
    }

    // Convenience overload for non-card Damage.
    public IReadOnlyList<DamageResult> Damage(
        IReadOnlyList<Creature> targets,
        decimal amount,
        ValueProp props,
        Creature? dealer)
    {
        return Damage(targets, amount, props, dealer, cardSource: null, cardPlay: null);
    }

    // Mirrors CreatureCmd.Damage without mutating real Creature state.
    public IReadOnlyList<DamageResult> Damage(
        IReadOnlyList<Creature> targets,
        decimal amount,
        ValueProp props,
        Creature? dealer,
        PredictedCard? cardSource,
        CardPlay? cardPlay,
        ModifyDamageHookType modifyDamageHookType = ModifyDamageHookType.All)
    {
        if (dealer != null && State.GetCreature(dealer).IsDead || targets.Count == 0)
        {
            // Vanilla returns empty DamageResult shells when the dealer is dead. The simulator
            // only uses damage results to update prediction state, so no-op results are omitted.
            return [];
        }

        CombatDamageSource source = ResolveDamageSource(cardSource);
        var results = new List<DamageResult>();

        foreach (var originalTarget in targets)
        {
            if (!TryDamageTarget(
                    originalTarget,
                    amount,
                    props,
                    dealer,
                    cardSource,
                    cardPlay,
                    source,
                    out IReadOnlyList<DamageResult> targetResults, modifyDamageHookType))
            {
                return results;
            }
            results.AddRange(targetResults);
        }

        _ = ProcessDamageResults(results, dealer, cardSource, source);
        return results;
    }

    private IReadOnlyList<DamageResult> DamageSingleTarget(
        Creature target,
        decimal amount,
        ValueProp props,
        Creature? dealer,
        PredictedCard? cardSource,
        CardPlay? cardPlay)
    {
        if (dealer != null && State.GetCreature(dealer).IsDead)
            return [];
        CombatDamageSource source = ResolveDamageSource(cardSource);
        if (!TryDamageTarget(
                target,
                amount,
                props,
                dealer,
                cardSource,
                cardPlay,
                source,
                out IReadOnlyList<DamageResult> results))
        {
            return results;
        }
        _ = ProcessDamageResults(results, dealer, cardSource, source);
        return results;
    }

    // Mirrors the per-target body of CreatureCmd.Damage.
    private bool TryDamageTarget(
        Creature originalTarget,
        decimal amount,
        ValueProp props,
        Creature? dealer,
        PredictedCard? cardSource,
        CardPlay? cardPlay,
        CombatDamageSource source,
        out IReadOnlyList<DamageResult> results,
        ModifyDamageHookType modifyDamageHookType = ModifyDamageHookType.All)
    {
        results = [];
        var originalTargetState = State.GetCreature(originalTarget);
        if (originalTargetState.IsDead)
        {
            return true;
        }

        var modifiedAmount = HookMirrors.ModifyDamage(
            this,
            originalTarget,
            dealer, amount,
            props,
            cardSource,
            cardPlay, modifyDamageHookType);
        if (HasPendingChoice)
            return false;

        HookMirrors.BeforeDamageReceived(this, originalTarget, modifiedAmount, props, dealer, cardSource);
        if (HasPendingChoice) return false;

        var (original, preBlock, blockRedirect, redirected, beforeModifiers, firstModifiers, secondModifiers) =
            CalculateDamageResults(originalTarget, modifiedAmount, props, dealer, cardSource, DamagePreviewTiming.None);
        if (HasPendingChoice) return false;
        if (originalTarget.IsPlayer && dealer?.Side == CombatSide.Enemy && props.IsPoweredAttack()
            && !props.HasFlag(ValueProp.Unblockable) && State.CombatState is ICombatPredictionCardEventSink attacks)
            attacks.RecordIncomingAttack(originalTarget, preBlock?.OverkillDamage ?? (int)modifiedAmount);
        if (preBlock != null) ApplyLoss(preBlock, "pre_block_damage");
        if (blockRedirect != null) State.GetCreature(blockRedirect.Receiver).DamageBlock(blockRedirect.BlockedDamage, props);
        originalTargetState.DamageBlock(original.BlockedDamage, props);
        HookMirrors.AfterModifyingHpLostBeforeOsty(this, beforeModifiers);
        if (HasPendingChoice) return false;
        if (redirected != null) ApplyLoss(redirected, "damage");
        HookMirrors.AfterModifyingHpLostAfterOsty(this, firstModifiers);
        if (HasPendingChoice) return false;
        ApplyLoss(original, redirected is null ? "damage" : "redirected_damage");
        HookMirrors.AfterModifyingHpLostAfterOsty(this, secondModifiers);
        if (HasPendingChoice) return false;

        // DamageResults.AllResults enumerates the original receiver first.
        if (blockRedirect == null && preBlock == null && redirected == null)
            results = [original];
        else
        {
            List<DamageResult> all = [original];
            if (blockRedirect != null) all.Add(blockRedirect);
            if (preBlock != null) all.Add(preBlock);
            if (redirected != null) all.Add(redirected);
            results = all;
        }
        foreach (var result in results)
        {
            History.DamageReceived(result.Receiver, dealer, result, cardSource, source);
            if (State.CombatState is ICombatPredictionCardEventSink sink)
                sink.RecordDamageReceived(result.Receiver, dealer, result);
        }
        return true;

        void ApplyLoss(DamageResult result, string kind)
        {
            var state = State.GetCreature(result.Receiver);
            int before = state.CurrentHp;
            state.CurrentHp = Math.Max(0, before - result.UnblockedDamage);
            ActionRelicTriggers?.RecordHealth(kind, result.Receiver.CombatId, source,
                amount, result.UnblockedDamage, before, state.CurrentHp);
        }
    }

    internal readonly record struct HitResults(DamageResult Original, DamageResult? PreBlock,
        DamageResult? BlockRedirect, DamageResult? Redirected, IReadOnlyList<AbstractModel> BeforeModifiers,
        IReadOnlyList<AbstractModel> FirstModifiers, IReadOnlyList<AbstractModel> SecondModifiers);

    // CreatureCmd.GetDamageResults. Forecast overrides only affect this hit, never branch HP or block.
    internal HitResults CalculateDamageResults(Creature originalTarget, decimal modifiedAmount, ValueProp props,
        Creature? dealer, PredictedCard? cardSource, DamagePreviewTiming timing,
        int? hp = null, int? block = null, int? wuppyHp = null, int? ostyHp = null,
        Func<AbstractModel, bool>? filter = null)
    {
        var originalTargetState = State.GetCreature(originalTarget);
        var blockTarget = originalTarget.PetOwner?.Creature ?? originalTarget;
        var blockState = State.GetCreature(blockTarget);
        var preBlockTarget = ModifyPreBlockDamageTargetMirrors.Resolve(this, originalTarget, modifiedAmount, props, dealer, wuppyHp == 0);
        decimal remaining = modifiedAmount;
        DamageResult? preBlock = null;
        if (preBlockTarget is not null)
        {
            decimal petLoss = HookMirrors.ModifyHpLost(this, originalTarget, remaining, props,
                dealer, cardSource, timing, HpLossHookPhase.BeforeWuppy, out _, filter);
            var pet = State.GetCreature(preBlockTarget);
            preBlock = pet.CalculateLoss(petLoss, props, wuppyHp ?? pet.CurrentHp);
            preBlock.IntendedHpLoss = (int)remaining;
            preBlock.OriginalTarget = originalTarget;
            remaining = preBlock.OverkillDamage;
        }
        decimal blocked = props.HasFlag(ValueProp.Unblockable) ? 0m : Math.Min(block ?? blockState.Block, remaining);
        remaining = Math.Max(0m, remaining - blocked);
        decimal loss = HookMirrors.ModifyHpLost(this, originalTarget, remaining, props,
            dealer, cardSource, timing, HpLossHookPhase.BeforeOsty, out var beforeModifiers, filter);
        var receiver = ModifyUnblockedDamageTargetMirrors.Resolve(this, originalTarget, loss, props, dealer, ostyHp == 0);
        loss = HookMirrors.ModifyHpLost(this, receiver, loss, props,
            dealer, cardSource, timing, HpLossHookPhase.AfterOsty, out var firstModifiers, filter);

        var receivingState = State.GetCreature(receiver);
        DamageResult first = receivingState.CalculateLoss(loss, props,
            (receiver == originalTarget ? hp : ostyHp) ?? receivingState.CurrentHp);
        first.OriginalTarget = originalTarget;
        first.IntendedHpLoss = (int)remaining;
        DamageResult original = first;
        DamageResult? redirected = null;
        DamageResult? blockRedirect = null;
        IReadOnlyList<AbstractModel> secondModifiers = [];
        if (receiver != originalTarget)
        {
            redirected = first;
            decimal overflow = HookMirrors.ModifyHpLost(this, originalTarget, first.OverkillDamage, props,
                dealer, cardSource, timing, HpLossHookPhase.AfterOsty, out secondModifiers, filter);
            original = originalTargetState.CalculateLoss(overflow, props, hp ?? originalTargetState.CurrentHp);
            original.IntendedHpLoss = first.OverkillDamage;
        }
        original.BlockedDamage = (int)blocked;
        original.WasBlockBroken = blocked > 0 && (block ?? originalTargetState.Block) <= blocked;
        original.WasFullyBlocked = !props.HasFlag(ValueProp.Unblockable)
            && (blocked > 0 || (block ?? originalTargetState.Block) > 0) && (int)loss == 0;
        if (redirected is null && blockTarget != originalTarget)
        {
            blockRedirect = new DamageResult(blockTarget, props)
            {
                BlockedDamage = (int)blocked, IntendedHpLoss = first.OverkillDamage,
                WasBlockBroken = original.WasBlockBroken, WasFullyBlocked = original.WasFullyBlocked,
            };
        }
        return new(original, preBlock, blockRedirect, redirected, beforeModifiers, firstModifiers, secondModifiers);
    }

    // Mirrors the post-target DamageResult processing in CreatureCmd.Damage.
    private bool ProcessDamageResults(
        IEnumerable<DamageResult> results,
        Creature? dealer,
        PredictedCard? cardSource,
        CombatDamageSource source)
    {
        List<Creature>? killedCreatures = null;
        foreach (var damageResult in results)
        {
            var originalTarget = damageResult.Receiver;

            if (damageResult.WasBlockBroken)
            {
                HookMirrors.AfterBlockBroken(this, originalTarget, dealer);
                if (HasPendingChoice)
                    return false;
            }

            if (damageResult.UnblockedDamage > 0)
            {
                HookMirrors.AfterCurrentHpChanged(this, originalTarget, -damageResult.UnblockedDamage);
                if (HasPendingChoice)
                    return false;
            }

            HookMirrors.AfterDamageGiven(
                this,
                originalTarget,
                damageResult,
                damageResult.Props,
                dealer,
                cardSource);
            if (HasPendingChoice)
                return false;

            if (!damageResult.WasTargetKilled || !State.GetCreature(originalTarget).IsDead)
            {
                HookMirrors.AfterDamageReceived(
                    this,
                    originalTarget,
                    damageResult,
                    damageResult.Props,
                    dealer,
                    cardSource);
                if (HasPendingChoice)
                    return false;
            }
            else
            {
                (killedCreatures ??= []).Add(originalTarget);
                if (originalTarget.Side == CombatSide.Enemy
                    && originalTarget.CombatId is uint combatId)
                {
                    string targetId = originalTarget.Monster?.Id.Entry
                        ?? throw new InvalidOperationException("敌方伤害击杀缺少怪物模型 ID。");
                    ActionRelicTriggers?.RecordKill(combatId, targetId, source);
                }
            }
        }

        if (killedCreatures != null)
        {
            if (!Kill(killedCreatures, source: cardSource))
                return false;
        }
        else if (State.Players.All(player => State.GetCreature(player.Creature).IsDead))
            LoseCombat();
        return !HasPendingChoice;
    }

    // Convenience overload for Kill with a single target.
    public bool Kill(Creature creature, bool force = false, PredictedCard? source = null)
    {
        if (!KillWithoutCheckingWinCondition(creature, force, source: source))
            return false;
        if (State.Players.All(player => State.GetCreature(player.Creature).IsDead))
            LoseCombat();
        return !HasPendingChoice;
    }

    // Mirrors CreatureCmd.Kill.
    public bool Kill(IReadOnlyList<Creature> creatures, bool force = false, PredictedCard? source = null)
    {
        foreach (var creature in creatures)
        {
            if (!KillWithoutCheckingWinCondition(creature, force, source: source))
                return false;
        }

        if (State.Players.All(player => State.GetCreature(player.Creature).IsDead))
        {
            LoseCombat();
        }

        // Vanilla ends a player's turn when the player is killed, which is not simulated here.
        return !HasPendingChoice;
    }

    // Mirrors CreatureCmd.KillWithoutCheckingWinCondition, without recursion checks.
    private bool KillWithoutCheckingWinCondition(Creature creature, bool force, int recursion = 0, PredictedCard? source = null)
    {
        var creatureState = State.GetCreature(creature);
        var currentHp = creatureState.CurrentHp;
        bool wasAlive = creatureState.IsAlive;
        if (currentHp > 0)
        {
            var removed = creatureState.LoseHp(currentHp, ValueProp.Unblockable | ValueProp.Unpowered);
            if (creature.Side == CombatSide.Player && State.CombatState is ICombatPredictionCardEventSink costs)
                costs.RecordDirectKillHpLost(creature, removed.UnblockedDamage);
            HookMirrors.AfterCurrentHpChanged(this, creature, -currentHp);
            if (HasPendingChoice)
                return false;
        }

        HookMirrors.BeforeDeath(this, creature);
        if (HasPendingChoice)
            return false;

        AbstractModel? preventer = null;
        bool shouldDie = force || creatureState.MaxHp <= 0;
        if (!shouldDie)
            shouldDie = HookMirrors.ShouldDie(this, creature, out preventer);
        if (HasPendingChoice)
            return false;
        if (shouldDie)
        {
            if (wasAlive
                && creature.Side == CombatSide.Enemy
                && creature.CombatId is uint combatId)
            {
                string targetId = creature.Monster?.Id.Entry
                    ?? throw new InvalidOperationException("直接击杀缺少怪物模型 ID。");
                ActionRelicTriggers?.RecordKill(combatId, targetId, ResolveDamageSource(null));
            }
            bool shouldRemoveFromCombat = State.CombatState is ICombatPredictionCreatureSemantics semantics
                ? semantics.ShouldRemoveAfterDeath(creature)
                : Hook.ShouldCreatureBeRemovedFromCombatAfterDeath(State.CombatState, creature);
            if (HasPendingChoice)
                return false;

            HookMirrors.AfterDeath(this, creature, wasRemovalPrevented: false, source);
            if (HasPendingChoice)
                return false;

            // AfterDeath can revive a retained enemy before the attack's remaining effects.
            if (!creatureState.DefersDeathCleanup && creature.Side == CombatSide.Enemy && creatureState.IsAlive
                && State.CombatState is SimulatedCombatState revivedCombat)
                revivedCombat.RemovePowersAfterDeath(creature);

            var aliveTeammates = State.GetTeammatesOf(creature)
                .Where(c => State.GetCreature(c).IsAlive)
                .ToArray();

            if (!creatureState.DefersDeathCleanup && shouldRemoveFromCombat
                && creature.Side == CombatSide.Enemy && State.Enemies.Contains(creature))
                State.RemoveCreature(creature);

            bool isPrimaryEnemy = State.CombatState is ICombatPredictionCreatureSemantics primarySemantics
                ? primarySemantics.IsPrimaryEnemy(creature)
                : creature.IsPrimaryEnemy;

            // Enemy powers are cleaned by the deferred death pass; player powers are cleaned
            // in HandlePlayerDeath before orb and pet teardown.

            if (creature.Side == CombatSide.Enemy)
            {
                if (isPrimaryEnemy
                    && aliveTeammates.Length > 0
                    && aliveTeammates.All(c => State.CombatState is ICombatPredictionCreatureSemantics predicted
                        ? !predicted.IsPrimaryEnemy(c)
                        : c.IsSecondaryEnemy))
                {
                    if (!Kill(aliveTeammates))
                        return false;
                }
            }
            else if (creature.Player is { } player)
            {
                if (!HandlePlayerDeath(player))
                    return false;
            }
        }
        else
        {
            if (preventer == null)
            {
                throw new InvalidOperationException(
                    "死亡被阻止但没有返回对应的阻止者。");
            }
            HookMirrors.AfterDeath(this, creature, wasRemovalPrevented: true, source);
            if (HasPendingChoice)
                return false;
            HookMirrors.AfterPreventingDeath(this, preventer, creature);
            if (HasPendingChoice)
                return false;

            if (State.GetCreature(creature).IsDead)
            {
                if (recursion >= 10)
                    throw new InvalidOperationException("死亡被连续阻止十次后，生物仍未复活。");
                return KillWithoutCheckingWinCondition(creature, force, recursion + 1);
            }
        }
        return !HasPendingChoice;
    }

    // Mirrors the player-death flow in CreatureCmd.KillWithoutCheckingWinCondition.
    private bool HandlePlayerDeath(Player player)
    {
        var creatureState = State.GetCreature(player.Creature);
        if (!creatureState.DefersDeathCleanup && State.CombatState is SimulatedCombatState combat)
            combat.RemovePowersAfterDeath(player.Creature);

        var playerState = State.GetPlayerCombatState(player);
        playerState.OrbQueue.Clear();

        if (State.GetOsty(player) is { } osty && State.GetCreature(osty).IsAlive)
        {
            if (!Kill(osty, force: true))
                return false;
        }

        if (!creatureState.IsAttacking) DeactivatePlayerHooks(player);

        // Mirrors CombatManager.HandlePlayerDeath, which is only called when not all players are dead.
        if (!State.Players.All(p => State.GetCreature(p.Creature).IsDead))
        {
            RemoveFromCombat([.. playerState.AllCards]);

            // Vanilla calls PlayerCmd.Set{Energy,Stars} here, which in turn calls PlayerCmd.Lose{Energy,Stars}.
            // Technically, this can trigger some hooks, but since the player is dead, those hooks are not likely
            // to have any meaningful effect. Therefore, they are not mirrored here.
            playerState.LoseEnergy(playerState.Energy);
            playerState.LoseStars(playerState.Stars);
        }
        return !HasPendingChoice;
    }
}
