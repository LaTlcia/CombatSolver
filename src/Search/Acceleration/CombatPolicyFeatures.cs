using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

// Training and inference share this exact parent-only representation. No trial
// plays, cost hooks, RNG draws or reads from a player's live combat state.
internal static class CombatPolicyFeatures
{
    internal const int StateWidth = 40, ActionWidth = 24;

    internal static void WriteState(CombatPredictionSimulator simulator, Player player, Span<float> state)
    {
        if (state.Length != StateWidth) throw new ArgumentException("Expected 40 state features.", nameof(state));
        Span<float> row = stackalloc float[CombatValueFeatures.Width];
        CombatValueFeatures.Write(simulator, row);
        row[..StateWidth].CopyTo(state);
        if (simulator.State.Players.Count > 1)
        {
            var actor = simulator.State.GetPlayerCombatState(player);
            state[6] = actor.Energy / 4f;
            state[7] = actor.Stars / 8f;
            state[20] = actor.Hand.Cards.Count / 10f;
        }
    }

    internal static void WriteAction(CombatPredictionSimulator simulator, Player player,
        CardModel? card, PotionModel? potion, Creature? target, int energyCost, int starCost,
        PlanCardChoice? choice, Span<float> action, CardModel? revealed = null)
    {
        if (action.Length != ActionWidth) throw new ArgumentException("Expected 24 action features.", nameof(action));
        if (card != null && potion != null) throw new ArgumentException("Ambiguous action.");
        action.Clear();
        if (card == null && potion == null) { action[23] = -1; return; }
        var combat = (SimulatedCombatState)simulator.State.CombatState;
        var pc = simulator.State.GetPlayerCombatState(player);
        var variables = card?.DynamicVars ?? potion!.DynamicVars;
        int Read(string key) => variables.TryGetValue(key, out var v) ? v.IntValue : 0;
        int gain = Math.Max(0, Read("Energy")), stars = Math.Max(0, Read("Stars"));
        int energyAfter = Math.Max(0, pc.Energy - energyCost) + gain;
        int starsAfter = Math.Max(0, pc.Stars - starCost) + stars;
        action[0] = energyCost / 3f;
        action[1] = starCost / 5f;
        action[2] = energyAfter / 4f;
        action[3] = starsAfter / 10f;

        // Local prices are an affordability hint. Exact playability and payment
        // still go through the normal legality and replay paths.
        var hand = pc.Hand.Cards;
        int unlocked = 0, powers = 0, remaining = 0;
        for (int i = 0; i < hand.Count; i++)
        {
            var other = hand[i].Preview;
            if (ReferenceEquals(other, card) || other.Type is CardType.Status or CardType.Curse) continue;
            int energy = other.EnergyCost.CostsX ? 0 : other.EnergyCost.GetWithModifiers(CostModifiers.Local);
            int price = other.HasStarCostX ? 0 : Math.Max(0, other.CurrentStarCost);
            if (energy < 0 || energy > energyAfter || price > starsAfter) continue;
            remaining++;
            if (energy <= pc.Energy && price <= pc.Stars) continue;
            unlocked++;
            if (other.Type == CardType.Power) powers++;
        }
        action[4] = unlocked / 4f;
        action[5] = remaining / 6f;

        int damage = Math.Max(0, Read("Damage"));
        int hits = card == null ? 1 : Math.Max(1, CardMechanismFacts.AttackHits(card.Id.Entry, Read("Repeat")));
        float strike = damage == 0 ? 0 : Math.Max(0, damage +
            (card?.Type == CardType.Attack ? combat.GetAmount<StrengthPower>(player.Creature) : 0));
        float attack = hits * strike;
        var effect = card == null ? null : CardChoiceSupport.NativeEffect(card);
        bool generates = effect == PlanChoiceEffect.GenerateToHand || choice?.Effect == PlanChoiceEffect.GenerateToHand
            || potion != null && (PotionChoiceSupport.GeneratesCardChoice(potion) ||
                potion is CosmicConcoction or OrobicAcid or CunningPotion);
        int cards = Math.Max(0, Read("Cards"));
        int shivs = card == null ? 0 : CardMechanismFacts.ImmediateShivSupply(card.Id.Entry, cards, Read("Shivs"));
        int draw = generates || shivs > 0 || combat.GetAmount<NoDrawPower>(player.Creature) > 0 ? 0 : cards;
        action[6] = attack / 30f;
        action[7] = Read("Block") / 20f;
        action[8] = draw / 4f;
        action[9] = gain / 3f;
        action[10] = stars / 5f;
        action[11] = card?.Type == CardType.Power ? 1 : 0;
        action[12] = (Read("Forge") + Read("Summon") + Read("Charge")) / 10f;
        action[13] = generates ? 1 : shivs / 3f;

        if (target != null && target.Side == CombatSide.Enemy)
        {
            var victim = simulator.State.GetCreature(target);
            float durability = Math.Max(1, victim.CurrentHp + victim.Block);
            var groups = combat.CurrentAttacks(target);
            int threat = 0, strength = combat.GetAmount<StrengthPower>(target);
            for (int i = 0; i < groups.Count; i++)
                threat += groups[i].Repeats * Math.Max(0, groups[i].BaseDamage + strength);
            float fraction = attack / durability;
            action[14] = MathF.Log(1 + durability) / 6;
            action[15] = fraction >= 1 ? 1 : 0;
            action[16] = Math.Min(1, fraction) * threat / 30f;
            action[17] = Math.Min(1, fraction);
        }
        if (potion != null)
        {
            action[18] = PotionPrice(combat, player, potion) / 20f;
            action[23] = 1;
        }
        action[19] = powers + (potion is PowerPotion ? 1 : 0) + .25f * (unlocked + draw);
        float quality = ChoiceQuality(choice, revealed);
        action[20] = choice?.Effect == PlanChoiceEffect.MoveToDrawTop || effect == PlanChoiceEffect.MoveToDrawTop
            ? .25f + quality : 0;
        action[21] = quality;
        action[22] = card?.Type == CardType.Attack ? 1 : card?.Type == CardType.Skill ? -1 : 0;
    }

    // Token-only callers can still classify an option by its canonical type.
    // Only immutable metadata is shared between requests.
    private static readonly Lazy<HashSet<string>> PowerIds = new(() => ModelDb.AllCards
        .Where(c => c.Type == CardType.Power).Select(c => c.Id.Entry).ToHashSet(StringComparer.Ordinal));

    private static float ChoiceQuality(PlanCardChoice? choice, CardModel? revealed)
    {
        if (revealed != null)
            return (float)CardChoiceSupport.CardValue(revealed) / 20f +
                (revealed.Type == CardType.Power ? .5f : 0) + .15f * revealed.CurrentUpgradeLevel;
        if (choice == null) return 0;
        float score = 0;
        for (int i = 0; i < choice.Cards.Count; i++)
        {
            var token = choice.Cards[i];
            score += (PowerIds.Value.Contains(token.CardId) ? .9f : .25f) + .15f * token.UpgradeLevel;
        }
        return choice.Effect is PlanChoiceEffect.Exhaust or PlanChoiceEffect.Discard ? -score : score;
    }

    private static int PotionPrice(SimulatedCombatState combat, Player player, PotionModel potion)
    {
        for (int slot = 0; slot < combat.PotionSlotCount(player); slot++)
            if (ReferenceEquals(combat.GetPotionAtSlot(player, slot), potion)
                && combat.IsFreeEntropicPotionAtSlot(player, slot)) return 0;
        if (potion is PotionShapedRock)
        {
            var owned = combat.RelicsOf(player);
            for (int i = 0; i < owned.Count; i++)
                if (owned[i] is PetrifiedToad { IsMelted: false }) return 0;
        }
        return PotionUsePolicy.StrategicHpCost(potion);
    }
}
