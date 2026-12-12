using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal enum TheftStage { Predicted, Stolen, AvailableAsReward, EscapedWithCard }

internal sealed record HopperCard(ulong Seat, uint? Hopper, string CardId, int Upgrade, string? Enchantment,
    int EnchantmentAmount, int? DeckSlot, TheftStage Stage);

// Immutable snapshots are shared across forks. Physical deck positions refer to the captured combat root.
internal sealed record HopperTheftForecast(bool Attempted, HopperCard[] Cards)
{
    internal static readonly HopperTheftForecast Before = new(false, []);

    internal static HopperTheftForecast? Capture(CombatState state)
    {
        if (!state.Enemies.Any(c => c.Monster is ThievingHopper)) return null;
        var cards = state.Enemies.Where(c => c.Monster is ThievingHopper).SelectMany(c =>
            c.Powers.OfType<SwipePower>().Where(s => s.StolenCard != null)
                .Select(s => Describe(c, s.StolenCard!, null, TheftStage.Stolen))).ToArray();
        bool attempted = cards.Length != 0 || CombatManager.Instance.History.Entries.OfType<MonsterPerformedMoveEntry>()
            .Any(entry => entry.Move.Id == "THIEVERY_MOVE" && entry.Monster is ThievingHopper &&
                state.Enemies.Any(enemy => ReferenceEquals(enemy.Monster, entry.Monster)));
        return attempted ? new(true, cards) : Before;
    }

    internal static HopperCard Describe(Creature hopper, CardModel card, int? slot, TheftStage stage)
        => new(card.Owner.NetId, hopper.CombatId, card.Id.Entry, card.CurrentUpgradeLevel,
            card.Enchantment?.Id.Entry, card.Enchantment?.Amount ?? 0, slot, stage);

    internal static HopperTheftForecast? FromBranch(CombatPredictionSimulator sim)
    {
        var combat = (SimulatedCombatState)sim.State.CombatState;
        return combat.HopperForecast != null && !combat.HasPendingChoice &&
            (!sim.HasRisk || PredictionCoverage.Collect(sim).All(gap => gap.Compensated))
            ? combat.HopperForecast : null;
    }

    internal HopperTheftForecast Resolve(Creature hopper, TheftStage stage) =>
        Cards.Any(c => c.Hopper == hopper.CombatId) ? this with
        {
            Cards = Cards.Select(c => c.Hopper == hopper.CombatId ? c with { Stage = stage } : c).ToArray()
        } : this;

    internal bool SameAs(HopperTheftForecast other) =>
        Attempted == other.Attempted && Cards.SequenceEqual(other.Cards);
}
