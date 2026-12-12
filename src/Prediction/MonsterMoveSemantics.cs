using MegaCrit.Sts2.Core.Commands.Builders;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal static class MonsterMoveSemantics
{
    public static bool ApplyForecastMove(
        CombatPredictionSimulator simulator,
        SimulatedCombatState combat,
        ForecastMove move,
        Creature player,
        ISet<uint> processedEnemyDeaths,
        IReadOnlyList<PlanCardChoice>? plannedChoices = null,
        IReadOnlyList<Creature>? attackTargets = null)
    {
        using var action = simulator.BeginMonsterMove(move.Owner);
        SimCreatureState simulatedPlayer = simulator.State.GetCreature(player);
        MonsterMoveEffects.ApplyBeforeAttack(simulator, combat, move, player);
        if (simulator.HasPendingChoice)
            return simulatedPlayer.IsDead;
        bool fullyBlockedAttack = false;
        bool playerDied = false;
        AttackCommand? attackContext = move.AttackHits.Count > 0
            ? simulator.BeginAttackContext(
                new AttackCommand(0m)
                    .FromMonster(move.Owner.Monster
                        ?? throw new InvalidOperationException("预测攻击的所有者不是怪物。"))
                    .WithHitCount(0))
            : null;
        bool attackCompleted = attackContext == null;
        try
        {
            if (simulator.HasPendingChoice)
                return simulatedPlayer.IsDead;

            foreach (ForecastAttackHit hit in move.AttackHits)
            {
                int baseDamage = combat.AdjustMonsterMoveDamage(move.Owner, move.Move.Id, hit.BaseDamage);
                IReadOnlyList<DamageResult> results = attackTargets == null
                    ? DamagePlayer(simulator, combat, move.Owner, player, baseDamage)
                    : DamageTeam(simulator, combat, move.Owner, attackTargets, baseDamage);
                if (simulator.HasPendingChoice)
                    return simulatedPlayer.IsDead;
                simulator.AddAttackContextHit(attackContext!, results);
                foreach (DamageResult result in results)
                {
                    if (result.WasFullyBlocked)
                        fullyBlockedAttack = true;
                }
                CorePowerSupport.ApplyEnemyDeathPowers(
                    simulator,
                    combat,
                    combat.KnownEnemies,
                    processedEnemyDeaths);
                if (simulator.HasPendingChoice)
                    return simulatedPlayer.IsDead;
                if (attackTargets == null ? simulatedPlayer.IsDead : attackTargets.All(c => simulator.State.GetCreature(c).IsDead))
                {
                    playerDied = true;
                    break;
                }
                if (simulator.State.GetCreature(move.Owner).IsDead)
                    break;
            }

            attackCompleted = true;
        }
        finally
        {
            if (attackContext != null)
                simulator.EndAttackContext(attackContext, attackCompleted);
        }

        if (simulator.HasPendingChoice)
            return simulatedPlayer.IsDead;
        // Native eruption still kills its owner when the blast downs the last seat.
        if (playerDied && !(move.Owner.Monster is WaterfallGiant && move.Move.Id == "EXPLODE_MOVE"))
            return true;
        if (fullyBlockedAttack && combat.GetAmount<ImbalancedPower>(move.Owner) > 0)
        {
            if (move.Owner.Monster is BowlbugRock)
                combat.ForceStunnedMove(move.Owner, "HEADBUTT_MOVE");
            else
                combat.ForceStunnedMove(move.Owner);
            combat.StunNextMove(move.Owner);
        }
        MonsterMoveEffects.Apply(
            simulator,
            combat,
            move,
            player,
            out bool killedOwner,
            plannedChoices, attackTargets);
        if (simulator.HasPendingChoice)
            return simulatedPlayer.IsDead;
        if (killedOwner
            && move.Owner.CombatId is uint moveOwnerCombatId
            && !processedEnemyDeaths.Contains(moveOwnerCombatId))
        {
            CorePowerSupport.ApplyEnemyDeathPowers(
                simulator,
                combat,
                combat.KnownEnemies,
                processedEnemyDeaths);
            if (simulator.HasPendingChoice)
                return simulatedPlayer.IsDead;
        }
        simulator.SynchronizePowerAmountPredictionStates();
        PowerLifecycleSupport.ResolvePowerAmountChanges(simulator, combat);
        combat.NormalizeAeonglassWithers(simulator);
        combat.NormalizeCardAfflictions(simulator);
        return simulatedPlayer.IsDead;
    }

    internal static IReadOnlyList<DamageResult> DamageTeam(CombatPredictionSimulator simulator,
        SimulatedCombatState combat, Creature attacker, IReadOnlyList<Creature> players, int damage)
    {
        var targets = players.Where(c => simulator.State.GetCreature(c).IsAlive).ToArray();
        if (targets.Length == 1) return DamagePlayer(simulator, combat, attacker, targets[0], damage);
        using var source = simulator.PushDamageSource(CombatDamageSource.For(CombatDamageSourceKind.MonsterMove, attacker.Monster?.Id.Entry));
        return simulator.Damage(targets, damage, ValueProp.Move, attacker);
    }

    public static IReadOnlyList<DamageResult> DamagePlayer(
        CombatPredictionSimulator simulator,
        SimulatedCombatState combat,
        Creature attacker,
        Creature player,
        int baseDamage)
    {
        using var source = simulator.PushDamageSource(CombatDamageSource.For(CombatDamageSourceKind.MonsterMove, attacker.Monster?.Id.Entry));
        return simulator.Damage(player, baseDamage, ValueProp.Move, attacker);
    }
}
