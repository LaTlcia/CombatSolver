using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Mirrors.Hooks.Damage;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Commands.Builders;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;

namespace CombatSolver.Engine.InCombat.Mirrors.Hooks.Attack;

internal static class AimPowerMirrors
{
    internal static void CaptureRoot(CombatPredictionSimulator simulator, AimPower target, AimPower source)
    {
        var command = source.GetInternalData<AimPower.Data>().commandToModify;
        if (command != null)
            simulator.StateStore.GetReadOnly(target, command, static active => new Latched(active.ModelSource as CardModel));
    }

    internal static void BeforeAttack(AimPower power, BeforeAttackMirrorContext c)
    {
        var command = c.Command;
        if (command.Attacker != power.Owner || !command.DamageProps.IsPoweredAttack()
            || !command.DamageProps.HasFlag(ValueProp.FromArrow) || command.ModelSource is not (null or CardModel)) return;
        if (c.StateStore.TryGetReadOnly<Latched>(power, out _)) return;
        c.StateStore.Get(power, command, static active => new Latched(active.ModelSource as CardModel));
        c.StateStore.Get(power, (command, power.Amount), static args => new PendingArrowAttack(args.command, args.Amount));
    }

    internal static decimal ModifyDamageAdditive(AimPower power, ModifyDamageMirrorContext c)
    {
        if (c.Dealer != power.Owner || !c.Props.IsPoweredAttack() || !c.Props.HasFlag(ValueProp.FromArrow)) return 0;
        if (c.CardSource is not null && c.StateStore.TryGetReadOnly<Latched>(power, out var latched)
            && !c.CardSource.References(latched!.SourceIdentity)) return 0;
        return c.CardSource?.Preview is HeavyShot heavy ? heavy.ModifyAimAmount(power.Amount) : power.Amount;
    }

    internal static void AfterAttack(AimPower power, AfterAttackMirrorContext c) => CompleteOrAbort(power, c, true);

    internal static void CompleteOrAbort(AimPower power, AfterAttackMirrorContext c, bool completed)
    {
        if (!c.StateStore.TryGetReadOnly<PendingArrowAttack>(power, out var pending) || pending?.Command != c.Command) return;
        c.StateStore.Remove<PendingArrowAttack>(power);
        if (completed) ((SimulatedCombatState)c.CombatState).SetPowerAmount(power, power.Amount - pending.StartingAmount);
        else c.StateStore.Remove<Latched>(power);
    }

    internal static string Describe(AimPower power, CombatPredictionSimulator? simulator)
    {
        bool latched;
        CardModel? source;
        if (simulator is null)
        {
            var command = power.GetInternalData<AimPower.Data>().commandToModify;
            latched = command is not null;
            source = command?.ModelSource as CardModel;
        }
        else
        {
            if (simulator.StateStore.TryGetReadOnly<PendingArrowAttack>(power, out var active)) active!.AssertForkable();
            latched = simulator.StateStore.TryGetReadOnly<Latched>(power, out var state);
            source = state?.SourceIdentity;
        }
        if (!latched) return "ready";
        if (source is null) return "latched:null";
        int index = simulator is null
            ? Array.IndexOf(power.Owner.Player!.PlayerCombatState!.AllCards.ToArray(), source)
            : Array.FindIndex(simulator.State.GetPlayerCombatState(power.Owner.Player!).AllCards.ToArray(), card => card.References(source));
        return $"latched:{index}";
    }

    // Native Aim keeps its source identity if stacks were added mid-shot.
    // Only the in-flight command blocks a choice continuation.
    private sealed record Latched(CardModel? SourceIdentity) : IPredictionStateForkable
    {
        public object Fork(PredictionForkContext context) => this;
    }
}
