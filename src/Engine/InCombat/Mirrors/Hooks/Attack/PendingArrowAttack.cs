using CombatSolver.Engine.Common;
using MegaCrit.Sts2.Core.Commands.Builders;

namespace CombatSolver.Engine.InCombat.Mirrors.Hooks.Attack;

internal sealed class PendingArrowAttack(AttackCommand command, int startingAmount = 0)
    : IPredictionStateForkable, IPredictionForkBoundary
{
    internal AttackCommand Command { get; } = command;
    internal int StartingAmount { get; } = startingAmount;
    // A lethal hit may detach the target and its debuffs before AfterAttack
    // rebuilds the listener list. Drop only this command's orphaned bindings.
    internal static void ReleaseDetached(AfterAttackMirrorContext context)
    {
        var store = context.StateStore;
        if (!store.HasEntries<PendingArrowAttack>()) return;
        foreach (var (model, pending) in store.ReadEntries<PendingArrowAttack>())
            if (pending.Command == context.Command) store.Remove<PendingArrowAttack>(model);
    }

    public void AssertForkable() => throw new InvalidOperationException("Cannot fork an unresolved arrow attack.");
    public object Fork(PredictionForkContext context) => throw new InvalidOperationException("Cannot copy an unresolved arrow attack.");
}
