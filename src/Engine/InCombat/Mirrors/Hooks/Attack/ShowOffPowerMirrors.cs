using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Mirrors.Hooks.Card;
using CombatSolver.Engine.InCombat.Mirrors.Hooks.Death;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Commands.Builders;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver.Engine.InCombat.Mirrors.Hooks.Attack;

// The permanent card that owns the reward and the card that fired the
// arrow are different identities. Only the former outlives this play.
internal static class ShowOffPowerMirrors
{
    private sealed class Shot(PredictedCard source) : IPredictionStateForkable, IPredictionForkBoundary
    {
        internal PredictedCard Source { get; } = source;
        internal AttackCommand? Command;

        public void AssertForkable() => throw new InvalidOperationException("Cannot fork an unresolved Show Off shot.");
        public object Fork(PredictionForkContext context) => throw new InvalidOperationException("Cannot copy a Show Off shot.");
    }

    internal static void CheckRoot(ShowOffPower power)
    {
        var data = power.GetInternalData<ShowOffPower.Data>();
        if (data.shotSource != null || data.shotCommand != null)
            throw new PredictionUnsupportedException("Cannot capture a combat root during Show Off shot resolution.");
    }

    internal static void AfterShot(ShowOffPower power, ArrowMirrorContext c)
    {
        if (c.Player.Creature == power.Owner && c.Arrow != null && c.Source != null)
            c.StateStore.Get(power, c.Source, static source => new Shot(source));
    }

    internal static void BeforeAttack(ShowOffPower power, BeforeAttackMirrorContext c)
    {
        if (c.Command.Attacker == power.Owner && c.StateStore.TryGetReadOnly<Shot>(power, out var shot)
            && shot is { Command: null } && shot.Source.References(c.Command.ModelSource))
            shot.Command = c.Command;
    }

    internal static void AfterDeath(ShowOffPower power, AfterDeathMirrorContext c)
    {
        if (c.WasRemovalPrevented || c.Creature.Side == power.Owner.Side || c.Source == null
            || !c.StateStore.TryGetReadOnly<Shot>(power, out var shot) || shot?.Command == null
            || !shot.Source.References(c.Source.Preview)) return;
        var combat = (SimulatedCombatState)c.CombatState;
        foreach (var effect in combat.EffectivePowers())
            if (effect.Owner == c.Creature && (effect is IllusionPower ||
                effect is not MinionPower && !effect.ShouldOwnerDeathTriggerFatal())) return;

        c.StateStore.Remove<Shot>(power);
        combat.GrowShowOff(power);
        combat.SetPowerAmount(power, 0);
    }

    internal static void AfterAttack(ShowOffPower power, AfterAttackMirrorContext c)
        => CompleteOrAbort(power, c, completed: true);

    internal static void CompleteOrAbort(ShowOffPower power, AfterAttackMirrorContext c, bool completed)
    {
        if (!c.StateStore.TryGetReadOnly<Shot>(power, out var shot) || shot?.Command != c.Command) return;
        c.StateStore.Remove<Shot>(power);
        if (completed) ((SimulatedCombatState)c.CombatState).SetPowerAmount(power, 0);
    }

    internal static void AfterCardPlayed(ShowOffPower power, AfterCardPlayedMirrorContext c)
    {
        if (!c.StateStore.TryGetReadOnly<Shot>(power, out var shot) || shot?.Source.References(c.CardPlay.Card) != true)
            return;
        c.StateStore.Remove<Shot>(power);
        ((SimulatedCombatState)c.CombatState).SetPowerAmount(power, 0);
    }

    internal static void AbortCard(CombatPredictionSimulator simulator, CardPlay play)
    {
        var store = simulator.StateStore;
        if (!store.HasEntries<Shot>()) return;
        foreach (var (model, shot) in store.ReadEntries<Shot>())
            if (shot.Source.References(play.Card)) store.Remove<Shot>(model);
    }
}
