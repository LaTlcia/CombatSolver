using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal static partial class CardChoiceSupport
{
    // Keep CardValue unchanged: two embedded networks consume that exact feature.
    // Selection budgets use the richer estimate even before resolving a choice.
    internal static double DiscardLoss(CardModel card, int accelerant = 0)
    {
        if (card.Type is CardType.Status or CardType.Curse) return 0;
        var vars = card.DynamicVars;
        double loss = CardValue(card);
        if (card.Type == CardType.Attack && vars.TryGetValue("CalculatedDamage", out _))
            loss += Math.Max(0, DynamicVarBaseValue(vars, "CalculationBase") - DynamicVarBaseValue(vars, "Damage"));
        if (vars.TryGetValue(nameof(PoisonPower), out var poison) && poison.IntValue > 0)
            loss += IlsDamageWindow.Poison(poison.IntValue, accelerant, 3);
        loss += DynamicVarBaseValue(vars, nameof(DoomPower)) + 2 * DynamicVarBaseValue(vars, "Demise")
            + 5 * DynamicVarBaseValue(vars, "Energy") + 2 * DynamicVarBaseValue(vars, "Stars");
        return Math.Max(0, loss);
    }

    internal static bool SelectsDiscard(PlanAction move)
    {
        if (FromHand(move.Choice)) return true;
        if (move.NestedChoices != null)
            foreach (var choice in move.NestedChoices)
                if (FromHand(choice)) return true;
        return false;

        static bool FromHand(PlanCardChoice? choice) => choice is
            { SourcePile: PileType.Hand, Effect: PlanChoiceEffect.Discard or PlanChoiceEffect.DiscardAndDraw };
    }

    // Compare the *remaining* hands of siblings. This includes newly drawn cards
    // and avoids resolving stale selection tokens after a Sly play or reshuffle.
    internal static float RetainedAfterDiscard(CombatPredictionSimulator simulator, Player player)
    {
        var owner = simulator.State.GetPlayerCombatState(player);
        var combat = (SimulatedCombatState)simulator.State.CombatState;
        int accelerant = Math.Max(0, combat.GetAmount<AccelerantPower>(player.Creature));
        var hand = owner.Hand.Cards;
        int draw = owner.DrawPile.Cards.Count;
        bool shuffle = false;
        if (combat.GetAmount<NoDrawPower>(player.Creature) == 0
            && combat.GetAmount<RetainHandPower>(player.Creature) == 0)
            for (int i = 0; i < hand.Count; i++)
            {
                var card = hand[i].Preview;
                int count = card.DynamicVars.TryGetValue("Cards", out var cards) ? cards.IntValue : 0;
                if (SilentCardFlowFacts.DrawCount(card.Id.Entry, count, hand.Count) <= draw || !Affordable(owner, card)) continue;
                shuffle = true;
                break;
            }
        double value = 0;
        for (int i = 0; i < hand.Count; i++)
        {
            var card = hand[i].Preview;
            double loss = DiscardLoss(card, accelerant);
            if (loss == 0) continue;
            if (card.IsSlyThisTurn)
            {
                value -= Math.Min(16, loss);
                continue;
            }
            value += KeepValue(loss, IsOnlyCopy(owner, hand[i]), Affordable(owner, card), draw, shuffle);
        }
        return (float)value;
    }

    private static bool Affordable(SimPlayerCombatState owner, CardModel card)
    {
        int energy = card.EnergyCost.CostsX ? 0 : card.EnergyCost.GetWithModifiers(CostModifiers.Local);
        return energy >= 0 && energy <= owner.Energy && (card.HasStarCostX || card.CurrentStarCost <= owner.Stars);
    }

    private static bool IsOnlyCopy(SimPlayerCombatState owner, PredictedCard option)
    {
        return !HasAlternate(owner.Hand.Cards, option) && !HasAlternate(owner.DrawPile.Cards, option)
            && !HasAlternate(owner.DiscardPile.Cards, option);

        static bool HasAlternate(IReadOnlyList<PredictedCard> pile, PredictedCard held)
        {
            for (int j = 0; j < pile.Count; j++)
                if (!ReferenceEquals(pile[j], held) && pile[j].Preview.Id == held.Preview.Id) return true;
            return false;
        }
    }

    internal static double KeepValue(double value, bool rare, bool affordable, int untilShuffle, bool canShuffleNow)
    {
        double replacement = rare ? 1.25 : .8;
        // An unaffordable card returned just before a draw crosses the shuffle
        // can be seen next turn. Keeping it strands it outside that cycle.
        double access = affordable ? 1 : canShuffleNow ? -.3 : .15;
        return Math.Min(value, 32) * replacement * access * (1 + Math.Min(untilShuffle, 12) / 24d);
    }
}
