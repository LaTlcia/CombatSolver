using CombatSolver.Engine.InCombat.Mirrors.Hooks.Damage;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

// Value v2. Columns 0..39 are also the policy parent tower. All estimates read
// local costs and frozen models only, never gameplay hooks or live combat state.
internal static class CombatValueFeatures
{
    internal const int Width = 64;

    private static float Log(float value, float unit) => MathF.Log(1f + Math.Max(0, value) / unit);
    private static float Amount(CardModel card, string key)
        => (float)CardChoiceSupport.DynamicVarBaseValue(card.DynamicVars, key);
    private static float Damage(CardModel card)
        => Amount(card, "Damage") * Math.Max(1, Amount(card, "HitCount"));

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
        // Enemy durability includes future forms. Keep the lightest target's
        // effective cost and its share of current incoming damage separately.
        float hp = 0, future = 0, maximum = 0, lightest = float.MaxValue;
        float incoming = 0, removable = 0, totalMax = 0, concentration = 0;
        var enemies = c.KnownEnemies;
        for (int i = 0; i < enemies.Count; i++)
        {
            var e = enemies[i];
            var s = state.GetCreature(e);
            int effective = c.EffectiveEnemyHp(e, s);
            hp += effective;
            maximum = Math.Max(maximum, effective);
            future += Math.Max(0, effective - s.CurrentHp);
            totalMax += s.MaxHp;
            if (!s.IsAlive || !c.ContainsCreature(e)) continue;
            x[16] += .25f;
            int strength = c.GetAmount<StrengthPower>(e);
            int weak = c.GetAmount<WeakPower>(e);
            x[49] += strength / 10f;
            x[50] += weak / 6f;
            x[51] += c.GetAmount<VulnerablePower>(e) / 6f;
            x[60] += c.GetAmount<PoisonPower>(e) + (float)c.GetAmount<DoomPower>(e);
            var groups = c.CurrentAttacks(e);
            float damage = 0;
            for (int k = 0; k < groups.Count; k++)
            {
                var hit = groups[k];
                damage += Math.Max(0, hit.BaseDamage + (float)strength) * hit.Repeats;
                x[18] += hit.Repeats / 10f;
            }
            if (weak > 0) damage *= .75f;
            incoming += damage;
            concentration = Math.Max(concentration, damage);
            float cost = effective + (float)s.Block;
            if (cost < lightest || cost == lightest && damage > removable)
                (lightest, removable) = (cost, damage);
        }
        x[12] = Log(hp, 50);
        x[13] = Log(maximum, 50);
        x[14] = lightest == float.MaxValue ? 0 : Log(lightest, 30);
        x[15] = Log(totalMax + future, 100);
        x[17] = Log(incoming, 20);
        x[19] = x[16] > .25f && incoming > 0 ? removable / incoming : 0;
        x[48] = Log(concentration, 25);
        x[58] = Log(future, 50);
        x[59] = hp / Math.Max(1, totalMax + future);
        x[60] = Log(x[60], 10);
        x[39] = Log(c.RoundNumber, 3);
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
            x[0] = Math.Min(x[0], s.CurrentHp / 80f);
            x[1] += scale * s.CurrentHp / 80;
            x[2] += scale * Log(s.Block, 20);
            x[3] += scale * Log(pending, 20);
            x[4] = Math.Max(x[4], s.IsAlive ? Log(pending, Math.Max(1, s.CurrentHp)) : 3f);
            x[5] += scale * s.CurrentHp / Math.Max(1, s.MaxHp);
            x[6] += scale * pc.Energy / 4;
            x[7] += scale * pc.Stars / 8;
            x[8] += scale * (c.GetBaseMaxEnergy(p) + c.GetAmount<EnergyNextTurnPower>(seat)) / 4;
            x[9] += scale * (pc.Stars + c.GetAmount<StarNextTurnPower>(seat)) / 8;
            x[10] += scale * (engine.Draw + c.GetAmount<DrawCardsNextTurnPower>(seat)) / 3;
            x[11] += scale * Log(engine.Scaling + engine.Triggers + engine.Generation + engine.Draw, 3);
            x[32] += scale * Log(engine.Triggers, 2);
            x[33] += scale * Log(engine.Progress, .5f);
            x[34] += scale * Log(engine.Generation, 1);
            x[38] += scale * Log(pc.DrawPile.Cards.Count, 12);
            x[40] += scale * Log(c.GetCumulativeHpLost(seat), 15);
            x[41] += scale * Log(s.MaxHp - s.CurrentHp, 20);
            x[43] += scale * Log(pc.DiscardPile.Cards.Count, 8);
            x[52] += scale * c.GetAmount<StrengthPower>(seat) / 8;
            x[53] += scale * (c.GetAmount<DexterityPower>(seat) + c.GetAmount<FocusPower>(seat)) / 6;
            x[54] += scale * Log(engine.Defense, 10);
            x[55] += scale * pc.OrbQueue.Orbs.Count / 4;
            x[56] += scale * (pc.Arrows.Count + c.MelodyCount(p)) / 5;
            if (state.GetOsty(p) is { } pet) x[57] += scale * state.GetCreature(pet).CurrentHp / 30;

            // Local affordability is a ranking feature. The simulator remains
            // responsible for temporary play restrictions and external costs.
            var hand = pc.Hand.Cards;
            x[20] += scale * hand.Count / 10;
            float peak = 0, ready = 0, block = 0, forged = 0;
            int unplayable = 0, bound = 0;
            for (int k = 0; k < hand.Count; k++)
            {
                var card = hand[k].Preview;
                if (card.Type == CardType.Attack) x[21] += scale / 5;
                if (card.Type == CardType.Skill) x[22] += scale / 5;
                if (card.Type == CardType.Power) x[23] += scale / 3;
                if (card.CurrentUpgradeLevel > 0) x[46] += scale / 6;
                if (card.Affliction is Bound) bound++;
                int energy = card.EnergyCost.GetWithModifiers(CostModifiers.Local);
                bool playable = energy <= pc.Energy && card.CurrentStarCost <= pc.Stars
                    && card.Affliction is not Smog && !(card.Affliction is Bound && engine.BoundSpent)
                    && card.Type is not (CardType.Status or CardType.Curse);
                float damage = card is MindBlast ? pc.DrawPile.Cards.Count : Damage(card);
                peak = Math.Max(peak, damage);
                if (card is SovereignBlade) forged += damage;
                if (!playable) { unplayable++; continue; }
                if (energy == 0 && card.CurrentStarCost <= 0) x[25] += scale / 4;
                x[26] += scale / 6;
                ready += damage;
                block += Amount(card, "Block");
                x[29] += scale * Amount(card, "Cards") / 5;
                x[30] += scale * (Amount(card, "Energy") + .5f * Amount(card, "Stars")) / 4;
            }
            x[24] += scale * (unplayable + .5f * bound) / Math.Max(1, hand.Count);
            x[27] += scale * Log(ready, 20);
            x[28] += scale * Log(block, 15);
            x[42] += scale * Log(hp - ready, 40);
            x[45] += scale * Log(peak, 15);
            x[47] += scale * Log(pending - block, 15);
            for (int pile = 0; pile < 2; pile++)
            {
                var cards = pile == 0 ? pc.DrawPile.Cards : pc.DiscardPile.Cards;
                for (int j = 0; j < cards.Count; j++)
                {
                    var card = cards[j].Preview;
                    if (card is SovereignBlade) forged += Damage(card);
                    if (card.Type == CardType.Power) x[44] += scale / 8;
                }
            }
            x[31] += scale * Log(forged, 20);
            if (pc.DrawPile.TopCard is { } top)
                x[63] += scale * Log((float)CardChoiceSupport.CardValue(top.Preview), 10);
            bool renewable = false;
            var relics = c.RelicsOf(p);
            for (int j = 0; j < relics.Count; j++)
            {
                if (relics[j] is PetrifiedToad { IsMelted: false }) renewable = true;
                if (relics[j] is CentennialPuzzle { IsMelted: false } puzzle
                    && simulator.StateStore.TryGetReadOnly<CentennialPuzzlePredictionState>(puzzle, out var window)
                    && !window!.UsedThisCombat && c.GetAmount<NoDrawPower>(seat) <= 0)
                    x[35] += scale * (pending > 0 && pending < s.CurrentHp ? 1f : .25f);
            }
            int slots = c.PotionSlotCount(p);
            for (int j = 0; j < slots; j++)
            {
                if (c.GetPotionAtSlot(p, j) is not { } potion) continue;
                x[61] += scale / 4;
                int price = c.IsFreeEntropicPotionAtSlot(p, j) ? 0 :
                    PotionUsePolicy.StrategicHpCost(potion, renewable && potion is PotionShapedRock);
                x[36] += scale * price / 40;
                x[62] = Math.Max(x[62], price / 15f);
            }
        }
        var uses = c.PotionUses;
        for (int j = 0; j < uses.Count; j++)
            if (!uses[j].Automatic) x[37] += scale * uses[j].StrategicHpCost / 40;
    }
}
