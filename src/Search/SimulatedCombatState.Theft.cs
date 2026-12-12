using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class SimulatedCombatState
{
    internal HopperTheftForecast? HopperForecast { get; private set; }
    private Dictionary<CardModel, int>? _hopperDeckSlots;

    private void CaptureHopper(CombatState state)
    {
        HopperForecast = HopperTheftForecast.Capture(state);
        if (HopperForecast == null) return;
        // Native PowerModel.DeepCloneFields reads the prototype's DynamicVars.
        // Materialize them at root capture before a detached steal creates its first Swipe instance.
        _ = ModelDb.Power<SwipePower>().DynamicVars;
        _ = ModelDb.Power<FlutterPower>().DynamicVars;
        _hopperDeckSlots = new(ReferenceEqualityComparer.Instance);
        foreach (var player in state.Players)
            for (int index = 0; index < player.Deck.Cards.Count; index++)
                _hopperDeckSlots[player.Deck.Cards[index]] = index;
    }

    internal void FinishHopperTheft() => HopperForecast = (HopperForecast ?? HopperTheftForecast.Before) with { Attempted = true };
    internal void RecordHopperCard(Creature hopper, CardModel card)
    {
        int? slot = card.DeckVersion != null && _hopperDeckSlots?.TryGetValue(card.DeckVersion, out var index) == true ? index : null;
        var current = HopperForecast ?? HopperTheftForecast.Before;
        HopperForecast = new(true, [..current.Cards, HopperTheftForecast.Describe(hopper, card, slot, TheftStage.Predicted)]);
    }

    private int? _outstandingStolenGold;
    private int? _outstandingStolenCards;

    public int OutstandingStolenResource(CombatPredictionSimulator simulator)
    {
        EnsureOutstandingStolenResourcesInitialized(simulator);
        return _outstandingStolenGold!.Value + _outstandingStolenCards!.Value;
    }

    public (int Gold, int Cards) UnrecoveredLoot(CombatPredictionSimulator simulator)
    {
        EnsureOutstandingStolenResourcesInitialized(simulator);
        return (_outstandingStolenGold!.Value, _outstandingStolenCards!.Value);
    }

    // Current theft is not permanent: a living thief may still be killed.
    // Reserve every resource held by a present living enemy as recoverable.
    // Only already irrecoverable loot remains in the optimistic final bucket.
    public int MinimumOutstandingStolenResource(CombatPredictionSimulator simulator)
    {
        int outstanding = OutstandingStolenResource(simulator);
        long recoverable = 0;
        foreach (var power in EffectivePowers())
        {
            if (!ContainsCreature(power.Owner) || !simulator.State.GetCreature(power.Owner).IsAlive)
                continue;
            recoverable += power switch
            {
                SwipePower { StolenCard: not null } => 1,
                HeistPower heist => Math.Max(0, heist.Amount),
                ThieveryPower thievery => Math.Max(0, thievery.DynamicVars.Gold.IntValue),
                _ => 0,
            };
        }
        return (int)Math.Max(0, outstanding - recoverable);
    }

    public void RecordStolenCard(CombatPredictionSimulator simulator)
    {
        EnsureOutstandingStolenResourcesInitialized(simulator);
        _outstandingStolenCards++;
    }

    public void RecoverStolenResources(CombatPredictionSimulator simulator, Creature dead)
    {
        EnsureOutstandingStolenResourcesInitialized(simulator);
        if (HopperForecast != null && dead.Monster is ThievingHopper)
            HopperForecast = HopperForecast.Resolve(dead, TheftStage.AvailableAsReward);
        foreach (var power in EffectivePowers().Where(power => ReferenceEquals(power.Owner, dead)))
        {
            switch (power)
            {
                case SwipePower { StolenCard: not null }:
                    _outstandingStolenCards = Math.Max(0, _outstandingStolenCards.GetValueOrDefault() - 1);
                    break;
                case HeistPower heist:
                    _outstandingStolenGold = Math.Max(0, _outstandingStolenGold.GetValueOrDefault() - heist.Amount);
                    break;
            }
        }
    }

    private void RecordStolenGold(CombatPredictionSimulator simulator, int amount)
    {
        EnsureOutstandingStolenResourcesInitialized(simulator);
        _outstandingStolenGold += amount;
    }

    private void EnsureOutstandingStolenResourcesInitialized(CombatPredictionSimulator simulator)
    {
        if (_outstandingStolenGold.HasValue)
            return;
        int gold = 0;
        int cards = 0;
        foreach (var power in EffectivePowers())
        {
            if (!simulator.State.GetCreature(power.Owner).IsAlive)
                continue;
            switch (power)
            {
                case SwipePower { StolenCard: not null }:
                    cards++;
                    break;
                case ThieveryPower thievery:
                    gold += Math.Max(0, thievery.DynamicVars.Gold.IntValue);
                    break;
                case HeistPower heist:
                    gold += Math.Max(0, heist.Amount);
                    break;
            }
        }
        _outstandingStolenGold = gold;
        _outstandingStolenCards = cards;
    }
}
