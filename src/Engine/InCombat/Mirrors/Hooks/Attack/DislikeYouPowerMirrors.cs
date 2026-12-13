using CombatSolver.Engine.Common;
using MegaCrit.Sts2.Core.Commands.Builders;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;

namespace CombatSolver.Engine.InCombat.Mirrors.Hooks.Attack;

internal static class DislikeYouPowerMirrors
{
    internal static void CheckRoot(DislikeYouPower power)
    {
        if (power.GetInternalData<DislikeYouPower.Data>().commandToModify != null)
            throw new PredictionUnsupportedException("Cannot capture a combat root during Dislike You attack resolution.");
    }

    internal static void BeforeAttack(DislikeYouPower power, BeforeAttackMirrorContext context)
    {
        var command = context.Command;
        if (command.DamageProps.IsPoweredAttack() && command.DamageProps.HasFlag(ValueProp.FromArrow)
            && command.SingleTarget == power.Owner && command.ModelSource is null or CardModel)
            context.StateStore.Get(power, command, static active => new PendingArrowAttack(active));
    }

    internal static void AfterAttack(DislikeYouPower power, AfterAttackMirrorContext context)
        => CompleteOrAbort(power, context, completed: true);

    internal static void CompleteOrAbort(DislikeYouPower power, AfterAttackMirrorContext context, bool completed)
    {
        if (!context.StateStore.TryGetReadOnly<PendingArrowAttack>(power, out var pending) || pending?.Command != context.Command) return;
        context.StateStore.Remove<PendingArrowAttack>(power);
        if (completed) ((SimulatedCombatState)context.CombatState).SetPowerAmount(power, 0);
    }
}
