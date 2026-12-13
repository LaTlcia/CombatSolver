using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Mirrors.Hooks.Damage;
using MegaCrit.Sts2.Core.Commands.Builders;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;

namespace CombatSolver.Engine.InCombat.Mirrors.Hooks.Attack;

internal static class QuietusPowerMirrors
{
    internal static void BeforeAttack(QuietusPower power, BeforeAttackMirrorContext context)
    {
        AttackCommand command = context.Command;
        if (command.Attacker == power.Owner && command.DamageProps.IsPoweredAttack()
            && command.DamageProps.HasFlag(ValueProp.FromArrow) && command.ModelSource is null or CardModel)
            context.StateStore.Get(power, command, static active => new PendingArrowAttack(active));
    }

    internal static decimal ModifyDamageMultiplicative(QuietusPower power, ModifyDamageMirrorContext context)
    {
        if (context.Dealer != power.Owner || !context.Props.IsPoweredAttack()
            || !context.Props.HasFlag(ValueProp.FromArrow)) return 1;
        context.StateStore.TryGetReadOnly<PendingArrowAttack>(power, out var pending);
        AttackCommand? command = pending?.Command;
        return command is not null && context.CardSource is not null
            && !context.CardSource.References(command.ModelSource) ? 1 : power.Amount;
    }

    internal static void AfterAttack(QuietusPower power, AfterAttackMirrorContext context)
        => CompleteOrAbort(power, context, completed: true);

    internal static void CompleteOrAbort(QuietusPower power, AfterAttackMirrorContext context, bool completed)
    {
        if (!context.StateStore.TryGetReadOnly<PendingArrowAttack>(power, out var pending) || pending?.Command != context.Command) return;
        context.StateStore.Remove<PendingArrowAttack>(power);
        if (completed) ((SimulatedCombatState)context.CombatState).SetPowerAmount(power, 0);
    }
}
