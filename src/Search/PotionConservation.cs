using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

// Only the bottle explicitly retained may differ. This intentionally also checks
// combat-only state when we cannot prove a difference disappears at settlement.
internal static class PotionConservation
{
    internal static bool EquivalentExceptBottle(CombatPredictionSimulator spent, CombatPredictionSimulator kept,
        ulong ownerId, int slot, PotionModel? originalBottle)
    {
        if (spent.TerminalStamp is not { Outcome: CombatTerminalOutcome.Victory } victory ||
            kept.TerminalStamp != victory || HasUnmodeledEffect(spent) || HasUnmodeledEffect(kept)) return false;
        var before = (SimulatedCombatState)spent.State.CombatState;
        var after = (SimulatedCombatState)kept.State.CombatState;
        var stolen = before.UnrecoveredLoot(spent);
        if (stolen != after.UnrecoveredLoot(kept) ||
            before.HopperForecast?.Attempted != after.HopperForecast?.Attempted ||
            !(before.HopperForecast?.Cards ?? []).SequenceEqual(after.HopperForecast?.Cards ?? []) ||
            // The numerical theft count alone cannot identify which physical deck card was lost.
            before.HopperForecast?.Cards.Any(card => !card.DeckSlot.HasValue) == true ||
            stolen.Cards != (before.HopperForecast?.Cards.Count(card => card.Stage == TheftStage.EscapedWithCard) ?? 0) ||
            before.LongTermResourceValue != after.LongTermResourceValue || before.GrowthRewards != after.GrowthRewards ||
            before.DeathSaveUseCount != after.DeathSaveUseCount || before.BrightestFlameMaxHpSpent != after.BrightestFlameMaxHpSpent ||
            !before.EscapedCreatures.SequenceEqual(after.EscapedCreatures) ||
            before.Players.Count != after.Players.Count ||
            !before.PotionUses.Where(u => u.Automatic).SequenceEqual(after.PotionUses.Where(u => u.Automatic))) return false;
        var owner = before.Players.SingleOrDefault(p => p.NetId == ownerId);
        if (owner == null || slot < 0 || slot >= before.PotionSlotCount(owner) ||
            before.GetPotionAtSlot(owner, slot) != null || originalBottle == null ||
            !ReferenceEquals(after.GetPotionAtSlot(owner, slot), originalBottle)) return false;
        // Suppress just this inventory difference on a disposable comparison fork.
        // Don't run the omitted item's OnUse or any relic hooks.
        var normalized = kept.Fork();
        var shadow = (SimulatedCombatState)normalized.State.CombatState;
        shadow.ConsumePotion(owner, slot);
        foreach (var p in before.Players)
        {
            if (!after.Players.Contains(p) || !before.RelicsOf(p).SequenceEqual(after.RelicsOf(p)) ||
                before.PotionSlotCount(p) != after.PotionSlotCount(p)) return false;
            for (int index = 0; index < before.PotionSlotCount(p); index++)
                if (!ReferenceEquals(before.GetPotionAtSlot(p, index), shadow.GetPotionAtSlot(p, index)) ||
                    before.IsFreeEntropicPotionAtSlot(p, index) != shadow.IsFreeEntropicPotionAtSlot(p, index))
                    return false;
            if (ContinuationStamp.CapturePredicted(p, spent, before.GetPlayerTurnNumber(p)) !=
                ContinuationStamp.CapturePredicted(p, normalized, shadow.GetPlayerTurnNumber(p))) return false;
            // Two copies with identical combat stats may still be different permanent cards.
            var spentDeck = spent.State.GetPlayerCombatState(p).AllCards.Select(c => c.Original.DeckVersion).Where(c => c != null);
            var keptDeck = kept.State.GetPlayerCombatState(p).AllCards.Select(c => c.Original.DeckVersion).Where(c => c != null);
            if (!spentDeck.SequenceEqual(keptDeck)) return false;
        }
        return true;
    }

    private static bool HasUnmodeledEffect(CombatPredictionSimulator sim) =>
        sim.HasRisk && PredictionCoverage.Collect(sim).Any(gap => !gap.Compensated);
}
