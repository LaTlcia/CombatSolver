using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

// Value v3. Fixed-width input shared by the teacher and both inference devices.
// No native hooks, live piles, synthetic plays or speculative shuffle draws.
internal static class CombatValueFeatures
{
    internal const int Width = 64;
    internal static float Log(float value, float unit) => MathF.Log(1f + Math.Max(0, value) / unit);
    internal static int Amount(CardModel card, string key)
        => card.DynamicVars.TryGetValue(key, out var v) ? v.IntValue : 0;

    internal static int ExtraTicks(CombatPredictionSimulator simulator, SimulatedCombatState combat)
    {
        int ticks = 0;
        var allies = combat.Allies;
        for (int i = 0; i < allies.Count; i++)
            if (simulator.State.GetCreature(allies[i]).IsAlive)
                ticks += Math.Max(0, combat.GetAmount<AccelerantPower>(allies[i]));
        return ticks;
    }

    internal static float Threat(SimulatedCombatState combat, Creature e)
    {
        var attacks = combat.CurrentAttacks(e);
        if (attacks.Count == 0) return 0;
        int strength = combat.GetAmount<StrengthPower>(e);
        float damage = 0;
        for (int k = 0; k < attacks.Count; k++)
            damage += Math.Max(0, attacks[k].BaseDamage + (float)strength) * attacks[k].Repeats;
        return combat.GetAmount<WeakPower>(e) > 0 ? damage * .75f : damage;
    }

    // No hit is credited through a new form. Forecast also respects Buffer,
    // Hardened Shell and Intangible. Doom is represented separately.
    internal readonly record struct Ticks(int Hp, int Shell, int Buffer, int Intangible)
    {
        internal static Ticks Read(SimulatedCombatState combat, SimCreatureState target)
            => new(target.CurrentHp, combat.GetAmount<HardenedShellPower>(target.Creature),
                combat.GetAmount<BufferPower>(target.Creature), combat.GetAmount<IntangiblePower>(target.Creature));

        internal int Damage(int poison, int extra, int turns) => poison <= 0 ? 0 :
            IlsDamageWindow.Forecast(Hp, poison, extra, 0, 0, 0, 0, 0, Shell, Buffer, Intangible, turns);
    }

    internal static void Write(CombatPredictionSimulator simulator, Span<float> x)
    {
        if (x.Length != Width) throw new ArgumentException("Expected one 64-float row.", nameof(x));
        x.Clear();
        var state = simulator.State;
        var c = (SimulatedCombatState)state.CombatState;
        var players = c.Players;
        int n = players.Count;
        if (n is < 1 or > 4) throw new InvalidOperationException("Unsupported seat count.");
        float scale = 1f / n;
        int extra = ExtraTicks(simulator, c);
        // 17..26 durability, future forms, lightest target, sleep and wake
        // thresholds, recurring armour, attribute drain and focus leverage.
        float hp = 0, future = 0, maximum = 0, lightest = float.MaxValue;
        float incoming = 0, removable = 0;
        var enemies = c.KnownEnemies;
        for (int i = 0; i < enemies.Count; i++)
        {
            var e = enemies[i];
            var s = state.GetCreature(e);
            int effective = c.EffectiveEnemyHp(e, s);
            hp += effective;
            maximum = Math.Max(maximum, effective);
            future += Math.Max(0, effective - s.CurrentHp);
            if (!s.IsAlive || !c.ContainsCreature(e)) continue;
            x[20] += .25f;
            float damage = Threat(c, e);
            incoming += damage;
            float cost = effective + (float)s.Block;
            if (cost < lightest || cost == lightest && damage > removable)
                (lightest, removable) = (cost, damage);
            int asleep = Math.Max(c.GetAmount<AsleepPower>(e), c.GetAmount<SlumberPower>(e));
            x[22] = Math.Max(x[22], asleep / 3f);
            if (asleep > 0) x[23] += Log(1f + s.Block, 10);
            x[24] += Log(c.GetAmount<PlatingPower>(e) + (float)c.GetAmount<BlockNextTurnPower>(e), 10);
            if (c.GetPredictedMoveId(e) is "SOUL_SIPHON_MOVE" or "DEBILITATING_SMOG" or "MIASMA") x[25]++;

            // 27..34 poison stacks, extra trigger count, cumulative windows
            // of 1/2/3 sides, Doom, Doom threshold and playable poison supply.
            int poison = Math.Max(0, c.GetAmount<PoisonPower>(e));
            if (poison > 0)
            {
                var ticks = Ticks.Read(c, s);
                x[27] += poison;
                for (int t = 1; t <= 3; t++) x[28 + t] += ticks.Damage(poison, extra, t);
            }
            int doom = Math.Max(0, c.GetAmount<DoomPower>(e));
            x[32] += doom;
            x[33] = Math.Max(x[33], Math.Min(1f, (float)doom / Math.Max(1, s.CurrentHp)));
        }
        x[17] = Log(hp, 50);
        x[18] = Log(maximum, 50);
        x[19] = Log(future, 50);
        x[21] = lightest == float.MaxValue ? 0 : Log(lightest, 30);
        x[26] = x[20] > .25f && incoming > 0 ? removable / incoming : 0;
        x[27] = Log(x[27], 10);
        x[28] = Log(extra, 1);
        for (int i = 29; i <= 32; i++) x[i] = Log(x[i], 20);
        x[0] = float.MaxValue;
        for (int i = 0; i < n; i++)
        {
            var p = players[i];
            var seat = p.Creature;
            var s = state.GetCreature(seat);
            var pc = state.GetPlayerCombatState(p);
            var engine = c.ReadValueEngine(simulator, seat);
            float threat = incoming * (c.GetAmount<VulnerablePower>(seat) > 0 ? 1.5f : 1f);
            float pending = Math.Max(0, threat - s.Block);
            // 0..9 survival, immediate exposure and available mitigation.
            x[0] = Math.Min(x[0], s.CurrentHp / 80f);
            x[1] += scale * s.CurrentHp / Math.Max(1, s.MaxHp);
            x[2] += scale * Log(s.Block, 20);
            x[3] += scale * Log(pending, 20);
            x[4] = Math.Max(x[4], s.IsAlive ? Log(pending, Math.Max(1, s.CurrentHp)) : 3f);
            x[5] += scale * Log(c.GetCumulativeHpLost(seat), 15);
            x[6] += scale * Log(threat, 20);
            x[7] += scale * Log(engine.Defense, 10);
            x[8] += scale * c.GetAmount<DexterityPower>(seat) / 6;
            // 10..16 current resources, next-turn supply, and playable fuel.
            x[10] += scale * pc.Energy / 4;
            x[11] += scale * pc.Stars / 8;
            x[12] += scale * (c.GetBaseMaxEnergy(p) + c.GetAmount<EnergyNextTurnPower>(seat)) / 4;
            x[13] += scale * (pc.Stars + c.GetAmount<StarNextTurnPower>(seat)) / 8;
            x[14] += scale * (engine.Draw + c.GetAmount<DrawCardsNextTurnPower>(seat)) / 3;

            // 47..55 realized scaling, automatic generation and summons.
            x[48] += scale * Log(engine.Triggers, 2);
            x[49] += scale * Log(engine.Generation, 1);
            x[50] += scale * Log(engine.Scaling, 2);
            x[51] += scale * c.GetAmount<StrengthPower>(seat) / 8;
            x[52] += scale * c.GetAmount<FocusPower>(seat) / 6;
            x[53] += scale * pc.OrbQueue.Orbs.Count / 4;
            x[54] += scale * c.MelodyCount(p) / 5;
            if (state.GetOsty(p) is { } pet) x[55] += scale * state.GetCreature(pet).CurrentHp / 30;
            x[63] += scale * Log(engine.Progress, .5f);
            WritePiles(pc, engine.BoundSpent, c.GetAmount<NoDrawPower>(seat) <= 0, scale, x);

            // 56..60 slot occupancy, price reserve, peak price, sunk price and uses.
            bool renewable = false;
            var relics = c.RelicsOf(p);
            for (int j = 0; j < relics.Count; j++)
                if (relics[j] is PetrifiedToad { IsMelted: false }) renewable = true;
            for (int j = 0, slots = c.PotionSlotCount(p); j < slots; j++)
            {
                if (c.GetPotionAtSlot(p, j) is not { } potion) continue;
                x[56] += scale / 4;
                int price = c.IsFreeEntropicPotionAtSlot(p, j) ? 0 :
                    PotionUsePolicy.StrategicHpCost(potion, renewable && potion is PotionShapedRock);
                x[57] += scale * price / 40;
                x[58] = Math.Max(x[58], price / 15f);
            }
        }
        var uses = c.PotionUses;
        for (int j = 0; j < uses.Count; j++)
            if (!uses[j].Automatic)
            {
                x[59] += scale * uses[j].StrategicHpCost / 40;
                x[60] += scale / 4;
            }
    }

    internal static bool Affordable(SimPlayerCombatState pc, CardModel card, bool boundSpent)
    {
        int cost = card.EnergyCost.CostsX ? 0 : card.EnergyCost.GetWithModifiers(CostModifiers.Local);
        return card.Type is not (CardType.Status or CardType.Curse) && cost >= 0 && cost <= pc.Energy &&
            (card.HasStarCostX || card.CurrentStarCost <= pc.Stars) && card.Affliction is not Smog &&
            !(card.Affliction is Bound && boundSpent);
    }

    internal static int Strike(CardModel card, SimPlayerCombatState pc)
    {
        if (card is MindBlast) return pc.DrawPile.Cards.Count;
        if (card is PreciseCut) return Math.Max(0, Amount(card, "CalculationBase") -
            pc.Hand.Cards.Count * Amount(card, "ExtraDamage"));
        return Math.Max(0, Amount(card, "Damage"));
    }

    internal static bool Core(CardModel card) => card.Type == CardType.Power || card is SovereignBlade ||
        Amount(card, nameof(PoisonPower)) > 0 || Amount(card, nameof(DoomPower)) > 0 ||
        Amount(card, "Damage") >= 12 || Amount(card, "Cards") >= 2;

    internal static int Draw(CardModel card, int handSize)
    {
        int count = Amount(card, "Cards");
        if (card is Expertise) return Math.Max(0, count - Math.Max(0, handSize - 1));
        int draw = SilentCardFlowFacts.DrawCount(card.Id.Entry, count, handSize);
        if (draw != 0 || count <= 0) return draw;
        if (CardMechanismFacts.ImmediateShivSupply(card.Id.Entry, count, Amount(card, "Shivs")) > 0 ||
            CardChoiceSupport.NativeEffect(card) == PlanChoiceEffect.GenerateToHand) return 0;
        return count;
    }

    // 35..46 cycle. A discard has a finite expected draw distance, not a
    // guaranteed position. The search's exact shuffle stream stays untouched.
    private static void WritePiles(SimPlayerCombatState pc, bool boundSpent, bool canDraw,
        float scale, Span<float> x)
    {
        var hand = pc.Hand.Cards;
        var draw = pc.DrawPile.Cards;
        var discard = pc.DiscardPile.Cards;
        x[35] += scale * hand.Count / 10;
        x[36] += scale * Log(draw.Count, 12);
        x[37] += scale * Log(discard.Count, 8);
        x[38] += scale * Log(draw.Count + discard.Count + hand.Count, 20);
        float nearest = float.MaxValue, ready = 0, block = 0, forged = 0, retained = 0;
        int core = 0, unavailable = 0, density = 0, drawCount = 0;
        for (int pile = 0; pile < 3; pile++)
        {
            var cards = pile == 0 ? hand : pile == 1 ? draw : discard;
            for (int j = 0; j < cards.Count; j++)
            {
                var card = cards[j].Preview;
                if (Core(card))
                {
                    core++;
                    if (pile != 0)
                        nearest = Math.Min(nearest, pile == 1 ? j + 1 : draw.Count + (discard.Count + 1) * .5f);
                }
                if (card is SovereignBlade) forged += Amount(card, "Damage") * Math.Max(1, Amount(card, "Repeat"));
                if (pile != 0) continue;
                if (card._hasSingleTurnRetain || card.LocalKeywords.Contains(CardKeyword.Retain))
                    retained += (float)CardChoiceSupport.CardValue(card);
                if (!Affordable(pc, card, boundSpent)) { unavailable++; continue; }
                int count = canDraw ? Draw(card, hand.Count) : 0;
                if (count > 0) density++;
                drawCount += count;
                x[15] += scale * Amount(card, "Energy") / 4;
                x[16] += scale * Amount(card, "Stars") / 6;
                x[34] += scale * Amount(card, nameof(PoisonPower)) / 10;
                ready += (float)Strike(card, pc) * Math.Max(1, CardMechanismFacts.AttackHits(card.Id.Entry, Amount(card, "Repeat")));
                block += Amount(card, "Block");
                if (card.Type == CardType.Power) x[45] += scale / 3;
                if (card.EnergyCost.GetWithModifiers(CostModifiers.Local) == 0 && card.CurrentStarCost <= 0)
                    x[46] += scale / 4;
            }
        }
        x[9] += scale * Log(block, 15);
        x[39] += scale * core / 10;
        x[40] += scale * (nearest == float.MaxValue ? 0 : 1 / nearest);
        x[41] += scale * density / Math.Max(1, hand.Count);
        x[42] += scale * Log(drawCount, 3);
        x[43] += scale * unavailable / Math.Max(1, hand.Count);
        x[44] += scale * Log(ready, 20);
        x[47] += scale * Log(forged, 20);
        // 61..63 retained hand, next draw and counter-trigger proximity.
        x[61] += scale * Log(retained, 15);
        if (pc.DrawPile.TopCard is { } top) x[62] += scale * Log((float)CardChoiceSupport.CardValue(top.Preview), 10);
    }
}
