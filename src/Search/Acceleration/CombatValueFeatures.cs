using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

// Row-major feature ABI. The trainer, every lane and both inference backends use
// this producer. Read only captured identities and the current shadow state.
internal static class CombatValueFeatures
{
    internal const int Width = 64;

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
        // 20..31 effective roster, future phases and current intent groups.
        float incoming = 0;
        var enemies = c.KnownEnemies;
        for (int i = 0; i < enemies.Count; i++)
        {
            var e = enemies[i];
            var s = state.GetCreature(e);
            int hp = c.EffectiveEnemyHp(e, s);
            x[20] += hp / 150f;
            x[21] += Math.Max(0, hp - s.CurrentHp) / 100f;
            if (!s.IsAlive || !c.ContainsCreature(e))
            {
                if (hp > 0) x[57] += .25f;
                continue;
            }
            x[22] += .25f;
            x[23] += s.Block / 40f;
            x[24] = Math.Max(x[24], s.CurrentHp / 120f);
            x[25] += c.GetAmount<StrengthPower>(e) / 10f;
            int weak = c.GetAmount<WeakPower>(e);
            x[26] += weak / 6f;
            x[27] += c.GetAmount<VulnerablePower>(e) / 6f;
            var groups = c.CurrentAttacks(e);
            float damage = 0;
            for (int k = 0; k < groups.Count; k++)
            {
                var hit = groups[k];
                damage += Math.Max(0, hit.BaseDamage + c.GetAmount<StrengthPower>(e)) * hit.Repeats;
                x[29] += hit.Repeats / 12f;
            }
            incoming += weak > 0 ? .75f * damage : damage;
            x[30] = Math.Max(x[30], damage / 50f);
            if (damage == 0) x[31] += .25f;
            int turns = c.GetAmount<SandpitPower>(e);
            if (turns > 0) x[56] = Math.Max(x[56], 1f / turns);
        }
        x[28] = incoming / 50f;
        for (int i = 0; i < n; i++)
        {
            var p = players[i];
            var seat = p.Creature;
            var s = state.GetCreature(seat);
            var pc = state.GetPlayerCombatState(p);
            // 0..11 seat HP, block and residual threat (>=1 means lethal).
            float threat = incoming * (c.GetAmount<VulnerablePower>(seat) > 0 ? 1.5f : 1f);
            x[3 * i] = s.CurrentHp / 80f;
            x[3 * i + 1] = s.Block / 40f;
            x[3 * i + 2] = !s.IsAlive ? 2 : Math.Max(0, threat - s.Block) / Math.Max(1, s.CurrentHp);
            // 12..19 available and deferred resources.
            x[12] += scale * pc.Energy / 4;
            x[13] += scale * pc.Stars / 10;
            x[14] += scale * pc.Arrows.Count / 6;
            x[15] += scale * c.GetAmount<DrawCardsNextTurnPower>(seat) / 4;
            x[16] += scale * c.GetAmount<EnergyNextTurnPower>(seat) / 4;
            x[17] += scale * c.GetAmount<NoDrawPower>(seat);
            x[18] += scale * s.MaxHp / 100;
            if (s.IsAlive) x[19] += .25f;
            // 32..41 four piles and hand composition.
            var hand = pc.Hand.Cards;
            x[32] += scale * hand.Count / 10;
            x[33] += scale * pc.DrawPile.Cards.Count / 20;
            x[34] += scale * pc.DiscardPile.Cards.Count / 20;
            x[35] += scale * pc.ExhaustPile.Cards.Count / 12;
            for (int k = 0; k < hand.Count; k++)
            {
                var card = hand[k].Preview;
                int category = card.Type switch { CardType.Attack => 36, CardType.Skill => 37, CardType.Power => 38, _ => 39 };
                x[category] += scale / 6;
                if (card.CurrentUpgradeLevel > 0) x[40] += scale / 6;
                if (card.EnergyCost.GetWithModifiers(CostModifiers.Local) <= pc.Energy) x[41] += scale / 6;
            }
            // 42..49 scaling and durable benefits.
            x[42] += scale * c.GetAmount<StrengthPower>(seat) / 10;
            x[43] += scale * c.GetAmount<DexterityPower>(seat) / 10;
            x[44] += scale * c.GetAmount<FocusPower>(seat) / 5;
            x[45] += scale * c.GetAmount<RitualPower>(seat) / 4;
            x[46] += scale * c.GetAmount<PlatingPower>(seat) / 10;
            x[47] += scale * c.GetAmount<BlockNextTurnPower>(seat) / 20;
            x[48] += scale * c.GetAmount<ThornsPower>(seat) / 10;
            x[49] += scale * c.RelicsOf(p).Count / 12;
            // 50..55 potion inventory and other scarce resources.
            int slots = c.PotionSlotCount(p);
            x[50] += scale * slots / 4;
            for (int slot = 0; slot < slots; slot++)
                if (c.GetPotionAtSlot(p, slot) != null) x[51] += scale / 4;
            x[53] += scale * c.GetAmount<ArtifactPower>(seat) / 3;
            x[54] += scale * c.GetAmount<BufferPower>(seat) / 3;
            x[55] += scale * c.GetAmount<IntangiblePower>(seat) / 3;
            // 56..63 special mechanics, summons, orbs, melodies and phase.
            if (state.GetOsty(p) is { } pet) x[58] += scale * state.GetCreature(pet).CurrentHp / 30;
            x[59] += scale * pc.OrbQueue.Orbs.Count / 5;
            x[60] += scale * c.MelodyCount(p) / 3;
            x[61] += scale * c.GetAmount<LullabyPower>(seat) / 4;
        }
        x[52] = c.PotionUses.Count * scale / 3;
        x[62] = (c.Allies.Count - n) * scale;
        x[63] = c.RoundNumber / 10f;
        for (int j = 0; j < Width; j++) x[j] = Math.Clamp(x[j], -3f, 3f);
    }
}
