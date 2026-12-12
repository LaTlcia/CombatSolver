using CombatSolver.Engine.InCombat.Simulation;
using CombatSolver.Engine.Common;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

// Shared manual-potion stages. A continuation enters Complete after the slot has been
// consumed and Use has run; ordinary replay uses the same prefix and completion body.
internal static class PotionExecutionSupport
{
    internal static bool Prepare(CombatPredictionSimulator simulator, SimulatedCombatState combat,
        PotionModel potion, int slot, Creature? target)
    {
        combat.ConsumePotion(potion.Owner, slot);
        combat.BeforePotionUsed(simulator, potion, target);
        if (combat.HasPendingChoice) return false;
        using (simulator.BeginCardOrPotionEffect(potion.Owner))
            return PotionOnUseSupport.Use(simulator, combat, potion, target);
    }

    internal static bool Complete(CombatPredictionSimulator simulator, SimulatedCombatState combat,
        PotionModel potion, Creature? target, PlanCardChoice? choice, int historyStart,
        ISet<uint> processedEnemyDeaths)
    {
        using (simulator.BeginCardOrPotionEffect(potion.Owner))
            if (choice != null && !PotionChoiceSupport.Apply(simulator, potion, choice, target?.Player))
            {
                // Only the listed native effects finish with a single resumable command.
                // Batch exhaust still owns a loop after the suspended card.
                if (simulator.HasCapturedExecutionContinuation && PotionChoiceContinuation.Supports(potion) &&
                    (choice.Effect != PlanChoiceEffect.Exhaust || choice.Cards.Count <= 1))
                    simulator.AppendExecutionContinuation(new PotionTail(potion, target, historyStart, processedEnemyDeaths));
                else simulator.RejectExecutionContinuation();
                return false;
            }
        return Finish(simulator, combat, potion, target, historyStart, processedEnemyDeaths);
    }

    private sealed record PotionTail(PotionModel Potion, Creature? Target, int HistoryStart, ISet<uint> Deaths)
        : ICombatPredictionExecutionFrame
    {
        public void PrepareFork(PredictionForkContext context) => SimulatedCombatState.ForkExecutionDeaths(Deaths, context);
        public ICombatPredictionExecutionFrame Fork(PredictionForkContext context)
            => this with { Deaths = context.RequireRemap(Deaths) };
        public bool Resume(CombatPredictionSimulator simulator)
            => Finish(simulator, (SimulatedCombatState)simulator.State.CombatState, Potion, Target, HistoryStart, Deaths);
    }

    private static bool Finish(CombatPredictionSimulator simulator, SimulatedCombatState combat,
        PotionModel potion, Creature? target, int historyStart, ISet<uint> processedEnemyDeaths)
    {
        using var dispatch = simulator.BeginExecutionDispatch();
        if (combat.HasPendingChoice) return false;
        if (simulator.State.GetCreature(potion.Owner.Creature).IsAlive)
            combat.AfterPotionUsed(simulator, potion, target);
        if (combat.HasPendingChoice) return false;
        simulator.SynchronizePowerAmountPredictionStates();
        PowerLifecycleSupport.ResolvePowerAmountChanges(simulator, combat);
        if (combat.HasPendingChoice) return false;
        TriggeredPowerSupport.CompensateHistorySince(simulator, combat, historyStart);
        if (combat.HasPendingChoice) return false;
        return CorePowerSupport.ApplyEnemyDeathPowers(simulator, combat, combat.KnownEnemies, processedEnemyDeaths);
    }
}
