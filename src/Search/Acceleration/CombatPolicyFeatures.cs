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
        // A fixed gather rather than a prefix. The action tower sees
        // persistent, draw-cycle and inventory signals even at T1.
        ReadOnlySpan<byte> map =
        [
            0, 1, 2, 3, 4, 5, 10, 11, 12, 14,     // health and actor resources
            17, 18, 19, 20, 22, 23, 24, 25, 26,   // enemy phase and pressure
            27, 28, 31, 32, 33, 34,               // delayed damage
            35, 36, 37, 39, 40, 41, 43,           // circulation
            47, 48, 50, 51, 53, 63,               // growth
            57, 59,                               // remaining and spent price
        ];
        for (int i = 0; i < map.Length; i++) state[i] = row[map[i]];
        if (simulator.State.Players.Count > 1)
        {
            var actor = simulator.State.GetPlayerCombatState(player);
            state[6] = actor.Energy / 4f;
            state[7] = actor.Stars / 8f;
            state[25] = actor.Hand.Cards.Count / 10f;
            state[26] = CombatValueFeatures.Log(actor.DrawPile.Cards.Count, 12);
            state[27] = CombatValueFeatures.Log(actor.DiscardPile.Cards.Count, 8);
        }
    }

    internal static void WriteAction(CombatPredictionSimulator simulator, Player player,
        CardModel? card, PotionModel? potion, Creature? target, int energyCost, int starCost,
        PlanCardChoice? choice, Span<float> action, CombatPredictionSimulator? after = null)
    {
        if (action.Length != ActionWidth) throw new ArgumentException("Expected 24 action features.", nameof(action));
        if (card != null && potion != null) throw new ArgumentException("Ambiguous action.");
        action.Clear();
        var combat = (SimulatedCombatState)simulator.State.CombatState;
        var pc = simulator.State.GetPlayerCombatState(player);
        var hand = pc.Hand.Cards;
        if (card == null && potion == null)
        {
            // Signed opportunity costs distinguish ending with idle fuel
            // and a playable engine piece from a mandatory pass.
            int usable = 0, cores = 0;
            bool bound = combat.ReadValueEngine(simulator, player.Creature).BoundSpent;
            for (int i = 0; i < hand.Count; i++)
            {
                var option = hand[i].Preview;
                if (!CombatValueFeatures.Affordable(pc, option, bound)) continue;
                usable++;
                if (CombatValueFeatures.Core(option)) cores++;
            }
            action[2] = -pc.Energy / 4f;
            action[3] = pc.Stars / 10f;
            action[4] = -cores / 4f;
            action[5] = -usable / 6f;
            action[23] = -1;
            return;
        }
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

        int damage = card == null ? Math.Max(0, Read("Damage")) : CombatValueFeatures.Strike(card, pc);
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
        int draw = generates || shivs > 0 || combat.GetAmount<NoDrawPower>(player.Creature) > 0 ? 0
            : card == null ? cards : CombatValueFeatures.Draw(card, hand.Count);
        action[6] = attack / 30f;
        action[7] = Read("Block") / 20f;
        action[8] = draw / 4f;
        action[11] = card?.Type == CardType.Power ? 1 : 0;
        action[12] = (Read("Forge") + Read("Summon") + Read("Charge")) / 10f;
        action[13] = generates ? 1 : shivs / 3f;

        int poison = Math.Max(0, Read(nameof(PoisonPower)));
        int doom = Math.Max(0, Read(nameof(DoomPower)));
        int advance = Math.Max(0, Read("Accelerant"));
        if (poison + doom + advance > 0)
        {
            // A new multiplier still has setup value before the first source
            // is drawn. Separate its interaction from the ordinary tick gain.
            action[10] = advance * .25f;
            int extra = CombatValueFeatures.ExtraTicks(simulator, combat);
            var enemies = combat.Enemies;
            for (int i = 0; i < enemies.Count; i++)
            {
                var e = enemies[i];
                if (target?.Side == CombatSide.Enemy && target != e) continue;
                var victim = simulator.State.GetCreature(e);
                if (!victim.IsAlive) continue;
                int stacks = Math.Max(0, combat.GetAmount<PoisonPower>(e));
                var window = CombatValueFeatures.Ticks.Read(combat, victim);
                int ordinary = window.Damage(stacks + poison, 0, 3) - window.Damage(stacks, 0, 3);
                action[9] += (ordinary + Math.Min(doom, Math.Max(0,
                    victim.CurrentHp - combat.GetAmount<DoomPower>(e)))) / 24f;
                if (extra > 0 || advance > 0)
                    action[10] += (window.Damage(stacks + poison, extra + advance, 3)
                        - window.Damage(stacks, extra, 3) - ordinary) / 24f;
            }
        }

        if (target != null && target.Side == CombatSide.Enemy)
        {
            var victim = simulator.State.GetCreature(target);
            float durability = Math.Max(1f, victim.CurrentHp + (float)victim.Block);
            float fraction = attack / durability;
            // Current plating has already granted this turn's block. Never
            // charge it twice. The parent separately records future income.
            action[14] = attack > 0 ? Math.Min(1, victim.Block / attack) : 0;
            action[15] = fraction >= 1 ? 1 : 0;
            action[16] = Math.Min(1, fraction) * CombatValueFeatures.Threat(combat, target) / 30f;
            if (combat.GetAmount<AsleepPower>(target) > 0 || combat.GetAmount<SlumberPower>(target) > 0)
                action[17] = attack > victim.Block ? 1 : attack > 0 ? -1 : 0;
        }
        if (potion != null)
        {
            action[18] = PotionPrice(combat, player, potion) / 20f;
            action[23] = 1;
        }
        // Preserve the >=1 protection boundary for guaranteed power access.
        // Charge bottle price only against the speculative follow-up yield.
        action[19] = powers + (potion is PowerPotion ? 1 : 0)
            + .25f * (unlocked + draw) / (1 + action[18]);
        if (draw > 0)
        {
            int taken = Math.Min(draw, pc.DrawPile.Cards.Count);
            float reach = draw > taken ? 1 : taken / (1f + pc.DrawPile.Cards.Count);
            for (int i = 0; i < taken; i++)
                if (CombatValueFeatures.Core(pc.DrawPile.Cards[i].Preview)) reach++;
            action[20] = reach;
        }
        float quality = ChoiceQuality(choice, Revealed(after, player, choice));
        action[21] = choice?.Effect == PlanChoiceEffect.MoveToDrawTop || effect == PlanChoiceEffect.MoveToDrawTop
            ? .25f + quality : quality;
        action[22] = card?.Type == CardType.Attack ? 1 : card?.Type == CardType.Skill ? -1 : 0;
    }

    // A reveal is scored only after the normal simulator has made the choice.
    // The initial action prior never sees the result of a random generation.
    private static CardModel? Revealed(CombatPredictionSimulator? after, Player player, PlanCardChoice? choice)
    {
        if (choice?.Cards is not { Count: 1 } || after == null) return null;
        var state = after.State.GetPlayerCombatState(player);
        var token = choice.Cards[0];
        if (choice.Effect == PlanChoiceEffect.MoveToDrawTop && state.DrawPile.TopCard is { } top && Matches(top.Preview))
            return top.Preview;
        if (choice.Effect == PlanChoiceEffect.GenerateToHand)
            for (int i = state.Hand.Cards.Count - 1; i >= 0; i--)
                if (Matches(state.Hand.Cards[i].Preview)) return state.Hand.Cards[i].Preview;
        return null;

        bool Matches(CardModel value) => value.Id.Entry == token.CardId && value.CurrentUpgradeLevel == token.UpgradeLevel;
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
        return choice.Effect is PlanChoiceEffect.Exhaust or PlanChoiceEffect.Discard
            or PlanChoiceEffect.DiscardAndDraw or PlanChoiceEffect.Transform ? -score : score;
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
