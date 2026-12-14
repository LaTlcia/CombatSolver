using CombatSolver.Engine.InCombat.Mirrors.Hooks.Card;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

// Value v5. Fixed-width input shared by the teacher and both inference devices.
// No native hooks, live piles, synthetic plays or speculative shuffle draws.
internal static class CombatValueFeatures
{
    internal const int Width = 96;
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

    internal static float Incoming(CombatPredictionSimulator sim, SimulatedCombatState combat)
    {
        float amount = 0;
        var enemies = combat.Enemies;
        for (int i = 0; i < enemies.Count; i++)
            if (sim.State.GetCreature(enemies[i]).IsAlive)
                amount += Threat(combat, enemies[i]);
        return amount;
    }

    internal static float Exposure(SimulatedCombatState combat, SimCreatureState seat, float incoming)
    {
        if (!seat.IsAlive || combat.GetAmount<CoveredPower>(seat.Creature) > 0) return 0;
        float factor = combat.GetAmount<VulnerablePower>(seat.Creature) > 0 ? 1.5f : 1;
        return Math.Max(0, incoming * factor - seat.Block);
    }

    internal static bool Retained(CardModel card, bool retainHand) =>
        (retainHand || card._hasSingleTurnRetain || card.LocalKeywords.Contains(CardKeyword.Retain))
        && !card.LocalKeywords.Contains(CardKeyword.Ethereal) && !card.HasTurnEndInHandEffect;

    internal static int NextEnergy(SimulatedCombatState c, Player p) =>
        Math.Max(0, c.GetBaseMaxEnergy(p) + c.GetAmount<EnergyNextTurnPower>(p.Creature));

    internal static int NextStars(SimulatedCombatState c, Player p, SimPlayerCombatState pc) =>
        Math.Max(0, pc.Stars + c.GetAmount<StarNextTurnPower>(p.Creature));

    internal static int NextDraw(SimulatedCombatState c, Player p) =>
        Math.Max(0, CombatManager.baseHandDrawCount + c.GetAmount<DrawCardsNextTurnPower>(p.Creature));

    internal static bool CanFund(CardModel card, int energy, int stars)
    {
        if (card.Type is CardType.Status or CardType.Curse || card.Affliction is Smog ||
            card.LocalKeywords.Contains(CardKeyword.Unplayable)) return false;
        int cost = card.EnergyCost.CostsX ? 0 : card.EnergyCost.GetWithModifiers(CostModifiers.Local);
        return cost >= 0 && cost <= energy && (card.HasStarCostX || card.CurrentStarCost <= stars);
    }

    // Known next draws stop at the first shuffle. A retained card occupies a
    // hand slot, an optional retain selection does not name a future card.
    // Coverage here is individual affordability plus aggregate demand, not a
    // sequence of plays. No hooks or speculative draws are run for a prior.
    internal struct NextHand
    {
        internal int RetainedCount, RetainSlots, Room, Known, Unknown, Ready, Cores, Energy, Stars;
        internal int Attack, Block, DrawCount, Fuel;
        internal float FirstCore, Order;
        internal readonly float Coverage => Ready / (float)Math.Max(1, Known + RetainedCount);

        internal static NextHand Read(SimulatedCombatState c, Player p, SimPlayerCombatState pc)
        {
            NextHand result = default;
            int energy = NextEnergy(c, p), stars = NextStars(c, p, pc);
            var seat = p.Creature;
            bool keep = c.GetAmount<RetainHandPower>(seat) > 0;
            var hand = pc.Hand.Cards;
            int eligible = 0;
            for (int i = 0; i < hand.Count; i++)
            {
                var card = hand[i].Preview;
                if (card.LocalKeywords.Contains(CardKeyword.Ethereal) || card.HasTurnEndInHandEffect) continue;
                if (!Retained(card, keep)) { eligible++; continue; }
                result.RetainedCount++;
                result.Observe(card, energy, stars, 0);
            }
            result.RetainSlots = Math.Min(eligible, Math.Max(0, c.GetAmount<WellLaidPlansPower>(seat)));
            result.Room = Math.Max(0, c.GetMaxHandSize(p) - result.RetainedCount);
            int draws = Math.Min(result.Room, NextDraw(c, p));
            var pile = pc.DrawPile.Cards;
            result.Known = Math.Min(draws, pile.Count);
            result.Unknown = draws - result.Known;
            for (int i = 0; i < result.Known; i++)
                result.Observe(pile[i].Preview, energy, stars, i + 1);
            return result;
        }

        private void Observe(CardModel card, int energy, int stars, int depth)
        {
            if (card.Type is CardType.Status or CardType.Curse) return;
            Energy += card.EnergyCost.CostsX ? energy : Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.Local));
            Stars += card.HasStarCostX ? stars : Math.Max(0, card.CurrentStarCost);
            if (!CanFund(card, energy, stars)) return;
            Ready++;
            if (Core(card))
            {
                Cores++;
                FirstCore = Math.Max(FirstCore, 1f / Math.Max(1, depth));
            }
            int attack = Math.Max(0, Amount(card, "Damage")) * Hits(card, energy, stars);
            int block = Math.Max(0, Amount(card, "Block"));
            int draws = Draw(card, CombatManager.baseHandDrawCount);
            int fuel = Math.Max(0, Amount(card, "Energy"));
            Attack += attack;
            Block += block;
            DrawCount += draws;
            Fuel += fuel;
            if (depth > 0)
                Order += (attack + block + draws * 4 + fuel * 5 + (card.Type == CardType.Power ? 8 : 0)) / (float)depth;
        }
    }

    internal static float TransferableBlock(SimulatedCombatState combat, Creature actor, CardModel card, int block)
    {
        if (card is Intercept) return block;
        if (CombatPredictionSimulator.GetTargetType(combat, card) is TargetType.AnyPlayer or TargetType.AnyAlly &&
            card is not Mimic)
            return block > 0 ? block : Math.Max(0, Amount(card, "CalculationBase"));
        return block > 1 && combat.GetAmount<BeaconOfHopePower>(actor) > 0 ? block / 2 : 0;
    }

    internal static float TransferablePotions(SimulatedCombatState combat, Player player, out int count)
    {
        float guard = 0;
        count = 0;
        for (int i = 0, slots = combat.PotionSlotCount(player); i < slots; i++)
        {
            if (combat.GetPotionAtSlot(player, i) is not { TargetType: TargetType.AnyPlayer } potion) continue;
            count++;
            if (potion is BlockPotion) guard += potion.DynamicVars.Block.IntValue;
        }
        return guard;
    }

    internal static int ExpiringStrength(SimulatedCombatState combat, Creature actor) =>
        combat.GetAmount<FlexPotionPower>(actor) + combat.GetAmount<SetupStrikePower>(actor)
        + combat.GetAmount<CoordinatePower>(actor);

    internal static int ExpiringDexterity(SimulatedCombatState combat, Creature actor) =>
        combat.GetAmount<SpeedPotionPower>(actor) + combat.GetAmount<AnticipatePower>(actor)
        + combat.GetAmount<FadePower>(actor);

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

    // Only ordinary exhausts trigger immediate counter draws. Ethereal cards
    // waiting for the post-flush callback are deliberately absent here.
    internal readonly record struct ExhaustWindow(int Period, int Left, int Embrace, int Block, bool Active)
    {
        internal static ExhaustWindow Read(CombatPredictionSimulator sim, SimulatedCombatState combat, Player player)
        {
            int period = 0, left = 0;
            var relics = combat.RelicsOf(player);
            for (int i = 0; i < relics.Count; i++)
                if (relics[i] is JossPaper { IsMelted: false } paper)
                {
                    period = paper.DynamicVars[JossPaper._exhaustAmountKey].IntValue;
                    left = period - combat.ReadRelicCounter(sim, paper) % period;
                    break;
                }
            var seat = player.Creature;
            return new(period, left, combat.GetAmount<DarkEmbracePower>(seat),
                combat.GetAmount<FeelNoPainPower>(seat), combat.WasCardExhaustedThisTurn(seat));
        }

        internal int Draws(int exhausted) => exhausted * Embrace +
            (Left > 0 && exhausted >= Left ? 1 + (exhausted - Left) / Period : 0);
        internal float Progress(int exhausted) => Left > 0 ? Math.Min(1f, (float)exhausted / Left) : 0;
    }

    internal static int BlockPerGain(SimulatedCombatState combat, Creature seat, CardModel card)
    {
        int block = Amount(card, "Block");
        if (block <= 0 || combat.GetAmount<NoBlockPower>(seat) > 0) return 0;
        block = Math.Max(0, block + combat.GetAmount<DexterityPower>(seat));
        return combat.GetAmount<FrailPower>(seat) > 0 ? block * 3 / 4 : block;
    }

    internal static int Hits(CardModel card, int energy, int stars) => card.EnergyCost.CostsX ? energy :
        card.HasStarCostX ? stars : CardMechanismFacts.AttackHits(card.Id.Entry, Amount(card, "Repeat"));

    // Reuse the one-use energy/star/discount solver. A boost scores only its
    // marginal payoff, after the source has left the hand and paid its cost.
    // A future window reads a fresh budget and just the known next hand.
    internal static int Window(CombatPredictionSimulator sim, Player player,
        int energy, int stars, int cap, bool boundSpent, Creature? target = null,
        CardModel? source = null, int strengthBonus = 0, int dexterityBonus = 0,
        bool next = false, bool allowDraw = true, bool strengthApplied = false)
    {
        var c = (SimulatedCombatState)sim.State.CombatState;
        var pc = sim.State.GetPlayerCombatState(player);
        var seat = player.Creature;
        var hand = next ? pc.DrawPile.Cards : pc.Hand.Cards;
        int count = next ? Math.Min(hand.Count, Math.Min(c.GetMaxHandSize(player),
            CombatManager.baseHandDrawCount + c.GetAmount<DrawCardsNextTurnPower>(seat))) : hand.Count;
        if (count <= 0 || cap <= 0) return 0;
        int depth = next || !allowDraw || c.GetAmount<NoDrawPower>(seat) > 0 ? 0 :
            Math.Min(pc.DrawPile.Cards.Count, c.GetMaxHandSize(player));
        int freeAttacks = next ? 0 : c.GetAmount<FreeAttackPower>(seat);
        int freeSkills = next ? 0 : c.GetAmount<FreeSkillPower>(seat);
        int freeAny = 0;
        if (!next && c.GetPower<VoidFormPower>(seat) is { } form)
            freeAny = Math.Max(0, form.Amount - sim.StateStore.Peek(form,
                () => new VoidFormPredictionState(form)).CardsPlayedThisTurn);
        if (source != null)
        {
            if (freeAny > 0) freeAny--;
            if (source.Type == CardType.Attack && freeAttacks > 0) freeAttacks--;
            if (source.Type == CardType.Skill && freeSkills > 0) freeSkills--;
        }
        // A team rollout sees the post-buff branch. Recover the pre-buff
        // baseline before rounding each hit under Weak or Vulnerable.
        int strength = c.GetAmount<StrengthPower>(seat) - (strengthApplied ? strengthBonus : 0);
        if (next) strength -= ExpiringStrength(c, seat);
        int turns = next ? 1 : 0;
        float multiplier = c.GetAmount<DoubleDamagePower>(seat) > turns ? 2f : 1f;
        if (c.GetAmount<WeakPower>(seat) > turns) multiplier *= .75f;
        if (target != null && c.GetAmount<VulnerablePower>(target) > turns) multiplier *= 1.5f;
        bool intangible = target != null && c.GetAmount<IntangiblePower>(target) > turns;
        bool dex = dexterityBonus > 0;
        if (dex && c.GetAmount<NoBlockPower>(seat) > 0) return 0;
        bool doubledBlock = dex && c.WasCardExhaustedThisTurn(seat);
        int size = count + depth;
        Span<StrategicEffectModel.TurnCard> cards = size <= 64
            ? stackalloc StrategicEffectModel.TurnCard[size] : new StrategicEffectModel.TurnCard[size];
        int used = 0, draws = 0;
        for (int i = 0; i < count + draws; i++)
        {
            bool held = i < count;
            var predicted = held ? hand[i] : pc.DrawPile.Cards[i - count];
            var card = predicted.Preview;
            if (!held) cards[used++] = default; // Preserve the price of reaching later draws.
            if (ReferenceEquals(card, source) || card.Type is CardType.Status or CardType.Curse ||
                card.Affliction is Smog || !next && boundSpent && card.Affliction is Bound) continue;
            int cost = card.EnergyCost.CostsX ? energy : card.EnergyCost.GetWithModifiers(CostModifiers.Local);
            int price = card.HasStarCostX ? stars : Math.Max(0, card.CurrentStarCost);
            bool waive = !card.EnergyCost.CostsX && !card.HasStarCostX && (freeAny > 0 ||
                card.Type == CardType.Attack && freeAttacks > 0 || card.Type == CardType.Skill && freeSkills > 0);
            if (cost < 0 || cost > energy && !waive || price > stars && freeAny == 0) continue;
            int copies = 1 + Math.Max(0, card.GetEnchantedReplayCount());
            int payoff = 0;
            if (dex && (Amount(card, "Block") > 0 || card.DynamicVars.TryGetValue("CalculatedBlock", out _)))
                payoff = dexterityBonus * copies * (doubledBlock && card is EvilEye ? 2 : 1);
            if (!dex && card.Type == CardType.Attack && !card.Tags.Contains(CardTag.OstyAttack))
            {
                int damage = Strike(card, pc);
                if (damage > 0)
                {
                    int hit = (int)(Math.Max(0, damage + strength) * multiplier);
                    if (strengthBonus > 0)
                        hit = (int)(Math.Max(0, damage + strength + strengthBonus) * multiplier) - hit;
                    if (intangible) hit = strengthBonus > 0 ? 0 : Math.Min(1, hit);
                    payoff = hit * copies * Hits(card, energy, stars);
                }
            }
            int draw = held && depth > 0 ? Math.Min(depth, Draw(card, count) * copies) : 0;
            if (payoff <= 0 && draw <= 0) continue;
            draws = Math.Min(depth, draws + draw);
            cards[held ? used++ : used - 1] = new(cost, price, draw, payoff, 0, waive ? card.Type : null);
        }
        int inHand = used - draws;
        return StrategicEffectModel.TurnPayoff(cards[..used], inHand, energy, stars, cap, 0,
            freeAttacks, freeSkills, freeAny).DamagePotential;
    }

    // Both native AfterDamageReceived hooks require positive unblocked damage
    // and compare remaining HP to the Power amount. A smaller line is harder.
    private static void WriteThreshold(CombatPredictionSimulator sim, SimulatedCombatState c,
        SimCreatureState enemy, int line, bool pending, float threat, float incoming, Span<float> x)
    {
        int gap = enemy.Block + Math.Max(1, enemy.CurrentHp - line);
        int now = 0, both = 0;
        bool saves = false;
        var players = c.Players;
        for (int i = 0; i < players.Count; i++)
        {
            var player = players[i];
            var seat = player.Creature;
            var s = sim.State.GetCreature(seat);
            if (!s.IsAlive) continue;
            var pc = sim.State.GetPlayerCombatState(player);
            bool bound = c.ReadValueEngine(sim, seat).BoundSpent;
            int hand = Window(sim, player, pc.Energy, pc.Stars, gap, bound, enemy.Creature, allowDraw: false);
            now += hand < gap && pc.DrawPile.Cards.Count > 0
                ? Window(sim, player, pc.Energy, pc.Stars, gap, bound, enemy.Creature) : hand;
            // Do not spend the same top cards twice. The two-turn alternative
            // holds them for the next draw and spends only today's hand now.
            both += hand + Window(sim, player, c.GetBaseMaxEnergy(player) + c.GetAmount<EnergyNextTurnPower>(seat),
                pc.Stars + c.GetAmount<StarNextTurnPower>(seat), gap, false, enemy.Creature, next: true);
            float factor = c.GetAmount<VulnerablePower>(seat) > 0 ? 1.5f : 1;
            float life = s.CurrentHp + (float)s.Block;
            saves |= incoming * factor >= life && (incoming - threat) * factor < life;
        }
        float distance = (float)gap / Math.Max(1, enemy.MaxHp);
        float cover = Math.Min(1f, (float)now / gap);
        float rescued = !pending && saves && now >= gap ? 1 : 0;
        // Keep all four fields attached to the same enemy, preferring a save.
        if (x[6] > 0 && (rescued < x[41] || rescued == x[41] &&
            (cover < x[13] || cover == x[13] && distance >= x[6]))) return;
        x[6] = distance;
        x[13] = cover;
        x[38] = Math.Min(1f, (float)Math.Max(now, both) / gap);
        x[41] = rescued;
    }

    // This projection is read only after a real choice has settled. It shares
    // the Value hand pass, without walking draw/discard piles or future turns.
    internal static void WriteChoiceResources(CombatPredictionSimulator simulator, Span<float> x)
    {
        x.Clear();
        var state = simulator.State;
        var c = (SimulatedCombatState)state.CombatState;
        var enemies = c.KnownEnemies;
        float hp = 0, incoming = 0;
        for (int i = 0; i < enemies.Count; i++)
        {
            var e = enemies[i];
            var s = state.GetCreature(e);
            hp += c.EffectiveEnemyHp(e, s);
            if (s.IsAlive && c.ContainsCreature(e)) incoming += Threat(c, e);
        }
        x[17] = Log(hp, 50);
        float scale = 1f / c.Players.Count;
        for (int i = 0; i < c.Players.Count; i++)
        {
            var p = c.Players[i];
            var seat = p.Creature;
            float threat = incoming * (c.GetAmount<VulnerablePower>(seat) > 0 ? 1.5f : 1f);
            x[3] += scale * Log(threat - state.GetCreature(seat).Block, 20);
            WritePiles(state.GetPlayerCombatState(p), c.ReadValueEngine(simulator, seat).BoundSpent,
                c.GetAmount<NoDrawPower>(seat) <= 0, scale, x, c, seat,
                c.WasCardExhaustedThisTurn(seat), team: false, handOnly: true);
        }
    }

    // The teacher and the shared Policy state use the original observations.
    // Project only the Value input, before either SIMD or device dispatch.
    internal static void WriteForValue(CombatPredictionSimulator simulator, Span<float> x)
    {
        Write(simulator, x);
        ProjectValue(x);
    }

    internal static void ProjectValue(Span<float> x)
    {
        // Observations contain per-seat means. Recover the team potion price and
        // a lower bound on cumulative HP loss (geometric mean <= arithmetic mean).
        // This transform is exact for one seat. The cost head uses 40 HP per unit.
        int seats = 1 + (int)MathF.Round(3 * x[87]);
        x[59] = x[59] * seats + (15f / 40) * (MathF.Exp(x[5]) - 1) * seats;
        float pending = 20 * (MathF.Exp(x[3]) - 1);
        float guard = 15 * (MathF.Exp(x[9]) - 1);
        float playable = 10 * x[35] * Math.Max(0, 1 - x[43]);
        float energy = 4 * (x[10] + x[15]);
        x[67] = x[44] + x[29] - x[17];
        x[72] = Log(pending - guard, 15);
        x[90] = x[44] * Math.Clamp(energy / Math.Max(1, playable), 0, 1);
    }

    internal static void Write(CombatPredictionSimulator simulator, Span<float> x)
    {
        if (x.Length != Width) throw new ArgumentException($"Expected one {Width}-float row.", nameof(x));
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
        for (int i = 0; i < enemies.Count; i++)
        {
            var e = enemies[i];
            if (!state.IsHittable(e) || !c.ContainsCreature(e)) continue;
            int line = Math.Max(c.GetAmount<PlowPower>(e), c.GetAmount<ShriekPower>(e));
            // The frozen line is relevant only before the application move.
            // Reusing it after a stun would award another break every turn.
            bool pending = line <= 0 && c.HasPendingBreakThreshold(e) && c.GetPredictedMoveId(e) == "STAMP_MOVE";
            if (pending) line = c.GetMonsterStaticInt(e, "PlowAmount");
            if (line > 0) WriteThreshold(simulator, c, state.GetCreature(e), line, pending, Threat(c, e), incoming, x);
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
        // 64..67 distinguish a frozen opening, a setup prompt and a side ending.
        x[64] = c.RoundNumber <= 1 ? 1 : 0;
        x[66] = c.HasPendingChoice ? 1 : 0;
        x[87] = (n - 1) / 3f;
        float lowestHp = float.MaxValue, transfers = 0, ownTransfer = 0, lowGap = 0;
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
            x[7] += scale * Log(engine.Defense, 10);
            x[8] += scale * c.GetAmount<DexterityPower>(seat) / 6;
            // 10..16 current resources, next-turn supply, and playable fuel.
            x[10] += scale * pc.Energy / 4;
            x[11] += scale * pc.Stars / 8;
            x[12] += scale * (c.GetBaseMaxEnergy(p) + c.GetAmount<EnergyNextTurnPower>(seat)) / 4;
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
            var exhaust = ExhaustWindow.Read(simulator, c, p);
            x[58] = Math.Max(x[58], exhaust.Progress(1));
            float support = WritePiles(pc, engine.BoundSpent, c.GetAmount<NoDrawPower>(seat) <= 0,
                scale, x, c, seat, exhaust.Active, n > 1 && s.IsAlive);

            if (pc.Phase is PlayerTurnPhase.Start or PlayerTurnPhase.AutoPrePlay) x[65] += scale;
            if (pc.Phase is PlayerTurnPhase.End or PlayerTurnPhase.AutoPostPlay) x[67] += scale;
            if (s.IsAlive)
            {
                // 68..82 retained slots, known order, future costs and coverage.
                var next = NextHand.Read(c, p, pc);
                x[68] += scale * next.Known / 5;
                x[69] += scale * next.Unknown / 5;
                x[70] += scale * next.RetainedCount / 5;
                x[71] += scale * next.RetainSlots / 3;
                x[72] += scale * next.Room / 10;
                x[73] += scale * next.Cores / 5;
                x[74] += scale * next.FirstCore;
                x[75] += scale * next.Coverage;
                x[76] += scale * Log(next.Energy, Math.Max(1, NextEnergy(c, p)));
                x[77] += scale * Log(next.Stars, Math.Max(1, NextStars(c, p, pc)));
                x[78] += scale * Log(next.Attack, 20);
                x[79] += scale * Log(next.Block, 15);
                x[80] += scale * Log(next.DrawCount, 3);
                x[81] += scale * Log(next.Order, 10);
                x[82] += scale * next.Fuel / 4;
                // 83..86 distinguish the expiring part from persistent stats.
                x[83] += scale * ExpiringStrength(c, seat) / 5;
                x[84] += scale * ExpiringDexterity(c, seat) / 5;
                if (c.GetAmount<DoubleDamagePower>(seat) == 1) x[85] += scale;
                if (c.GetAmount<NoDrawPower>(seat) == 1) x[86] += scale;
                // 87..95 keep HP, exposure, protection and available help tied
                // to the same living member. The recipient cannot aid itself.
                if (n > 1)
                {
                    support += TransferablePotions(c, p, out int shareable);
                    x[94] += shareable / 4f;
                    x[95] += pc.Energy / 8f + pc.Stars / 16f;
                }
                float gap = Exposure(c, s, incoming);
                if (s.CurrentHp < lowestHp || s.CurrentHp == lowestHp && gap > lowGap)
                {
                    lowestHp = s.CurrentHp;
                    ownTransfer = support;
                    lowGap = gap;
                    x[88] = s.CurrentHp / (float)Math.Max(1, s.MaxHp);
                    x[89] = Log(gap, 15);
                    x[90] = Log(s.Block, 15);
                }
                if (gap >= s.CurrentHp) x[91] += scale;
                transfers += support;
            }

            // 56/57/59 slot occupancy, price reserve and sunk price.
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
            }
        }
        x[92] = Log(transfers, 15);
        if (lowGap > 0) x[93] = Math.Clamp((transfers - ownTransfer) / lowGap, 0, 1);
        var uses = c.PotionUses;
        for (int j = 0; j < uses.Count; j++)
            if (!uses[j].Automatic)
                x[59] += scale * uses[j].StrategicHpCost / 40;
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
        if (card is Purity or Glow or GuidingStar or Relax or Plot) return 0;
        int draw = SilentCardFlowFacts.DrawCount(card.Id.Entry, count, handSize);
        if (draw != 0 || count <= 0) return draw;
        if (CardMechanismFacts.ImmediateShivSupply(card.Id.Entry, count, Amount(card, "Shivs")) > 0 ||
            CardChoiceSupport.NativeEffect(card) == PlanChoiceEffect.GenerateToHand) return 0;
        return count;
    }

    // 35..46 cycle. A discard has a finite expected draw distance, not a
    // guaranteed position. The search's exact shuffle stream stays untouched.
    private static float WritePiles(SimPlayerCombatState pc, bool boundSpent, bool canDraw,
        float scale, Span<float> x, SimulatedCombatState combat, Creature seat, bool exhausted, bool team,
        bool handOnly = false)
    {
        var hand = pc.Hand.Cards;
        var draw = pc.DrawPile.Cards;
        var discard = pc.DiscardPile.Cards;
        x[35] += scale * hand.Count / 10;
        x[36] += scale * Log(draw.Count, 12);
        x[37] += scale * Log(discard.Count, 8);
        float nearest = float.MaxValue, ready = 0, block = 0, forged = 0, retained = 0, transferable = 0;
        int core = 0, unavailable = 0, drawCount = 0;
        int conditionalEnergy = pc.Energy;
        for (int pile = 0; pile < (handOnly ? 1 : 3); pile++)
        {
            var cards = pile == 0 ? hand : pile == 1 ? draw : discard;
            for (int j = 0; j < cards.Count; j++)
            {
                var card = cards[j].Preview;
                if (!handOnly && Core(card))
                {
                    core++;
                    if (pile != 0)
                        nearest = Math.Min(nearest, pile == 1 ? j + 1 : draw.Count + (discard.Count + 1) * .5f);
                }
                if (!handOnly && card is SovereignBlade) forged += Amount(card, "Damage") * Math.Max(1, Amount(card, "Repeat"));
                if (pile != 0) continue;
                if (card._hasSingleTurnRetain || card.LocalKeywords.Contains(CardKeyword.Retain))
                    retained += (float)CardChoiceSupport.CardValue(card);
                if (!Affordable(pc, card, boundSpent)) { unavailable++; continue; }
                int count = canDraw ? Draw(card, hand.Count) : 0;
                drawCount += count;
                x[15] += scale * Amount(card, "Energy") / 4;
                x[16] += scale * Amount(card, "Stars") / 6;
                x[34] += scale * Amount(card, nameof(PoisonPower)) / 10;
                ready += (float)Strike(card, pc) * Math.Max(1, CardMechanismFacts.AttackHits(card.Id.Entry, Amount(card, "Repeat")));
                block += Amount(card, "Block");
                if (team && !card.LocalKeywords.Contains(CardKeyword.Unplayable))
                    transferable += TransferableBlock(combat, seat, card, BlockPerGain(combat, seat, card));
                if (exhausted && card is EvilEye)
                {
                    int cost = card.EnergyCost.GetWithModifiers(CostModifiers.Local);
                    if (cost <= conditionalEnergy)
                    {
                        conditionalEnergy -= cost;
                        int bonus = BlockPerGain(combat, seat, card);
                        x[60] += scale * bonus / 20;
                        block += bonus;
                    }
                }
                if (card.Type == CardType.Power) x[45] += scale / 3;
                if (card.EnergyCost.GetWithModifiers(CostModifiers.Local) == 0 && card.CurrentStarCost <= 0)
                    x[46] += scale / 4;
            }
        }
        x[9] += scale * Log(block, 15);
        x[39] += scale * core / 10;
        x[40] += scale * (nearest == float.MaxValue ? 0 : 1 / nearest);
        x[42] += scale * Log(drawCount, 3);
        x[43] += scale * unavailable / Math.Max(1, hand.Count);
        x[44] += scale * Log(ready, 20);
        x[47] += scale * Log(forged, 20);
        // 61..63 retained hand, next draw and counter-trigger proximity.
        x[61] += scale * Log(retained, 15);
        if (!handOnly && pc.DrawPile.TopCard is { } top) x[62] += scale * Log((float)CardChoiceSupport.CardValue(top.Preview), 10);
        return transferable;
    }
}
