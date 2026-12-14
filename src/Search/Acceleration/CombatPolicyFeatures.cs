using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

// The initial prior uses only the frozen parent. Once a real prompt is answered,
// its siblings can also compare the resources remaining on their own branches.
internal static class CombatPolicyFeatures
{
    internal const int StateWidth = 64, ActionWidth = 32;

    internal static void WriteState(CombatPredictionSimulator simulator, Player player, Span<float> state)
    {
        if (state.Length != StateWidth) throw new ArgumentException($"Expected {StateWidth} state features.", nameof(state));
        Span<float> row = stackalloc float[CombatValueFeatures.Width];
        CombatValueFeatures.Write(simulator, row);
        // A fixed gather rather than a prefix. The action tower sees
        // persistent, draw-cycle and inventory signals even at T1.
        ReadOnlySpan<byte> map =
        [
            0, 6, 2, 3, 4, 5, 10, 11, 12, 14,     // health, threshold distance and resources
            17, 13, 19, 20, 22, 38, 24, 41, 58,   // coverage, avoided lethal and exhaust counter
            27, 28, 31, 32, 33, 34,               // delayed damage
            35, 36, 37, 39, 40, 60, 43,           // circulation and activated block
            47, 48, 50, 51, 53, 63,               // growth
            57, 59,                               // remaining and spent price
            64, 65, 66, 67,                       // opening and pending phases
            87, 88, 89, 91, 92, 93,               // exposed seats and outside help
        ];
        for (int i = 0; i < map.Length; i++) state[i] = row[map[i]];
        int round = ((SimulatedCombatState)simulator.State.CombatState).RoundNumber;
        state[43] = (round - 1f) / (round + 3f); // Turn maturity at the parent decision.
        WriteSeat(simulator, player, state);
    }

    // Recompute every seat-relative coordinate, even when the previous seat
    // had a larger hand or rescue window. Never derive a seat from its ID.
    internal static void WriteSeat(CombatPredictionSimulator simulator, Player player, Span<float> state)
    {
        if (state.Length != StateWidth) throw new ArgumentException($"Expected {StateWidth} state features.", nameof(state));
        var sim = simulator.State;
        var combat = (SimulatedCombatState)sim.CombatState;
        var actor = sim.GetPlayerCombatState(player);
        state[6] = actor.Energy / 4f;
        state[7] = actor.Stars / 8f;
        state[25] = actor.Hand.Cards.Count / 10f;
        state[26] = CombatValueFeatures.Log(actor.DrawPile.Cards.Count, 12);
        state[27] = CombatValueFeatures.Log(actor.DiscardPile.Cards.Count, 8);
        var seat = player.Creature;
        var body = sim.GetCreature(seat);
        float threat = CombatValueFeatures.Incoming(simulator, combat);
        state[50] = body.CurrentHp / (float)Math.Max(1, body.MaxHp);
        state[51] = CombatValueFeatures.Log(body.Block, 15);
        state[52] = CombatValueFeatures.Log(CombatValueFeatures.Exposure(combat, body, threat), 15);
        float allyGap = 0, energy = 0;
        for (int i = 0; i < combat.Players.Count; ++i)
        {
            var other = combat.Players[i];
            if (other == player) continue;
            var ally = sim.GetCreature(other.Creature);
            if (!ally.IsAlive) continue;
            allyGap = Math.Max(allyGap, CombatValueFeatures.Exposure(combat, ally, threat));
            var resources = sim.GetPlayerCombatState(other);
            energy += resources.Energy / 8f + resources.Stars / 16f;
        }
        state[53] = CombatValueFeatures.Log(allyGap, 15);
        state[54] = energy;
        float support = CombatValueFeatures.TransferablePotions(combat, player, out int bottles);
        state[55] = bottles / 4f;
        int ready = 0, cores = 0;
        bool bound = combat.ReadValueEngine(simulator, seat).BoundSpent;
        foreach (var held in actor.Hand)
        {
            var card = held.Preview;
            if (!CombatValueFeatures.Affordable(actor, card, bound) || card.LocalKeywords.Contains(CardKeyword.Unplayable))
                continue;
            ready++;
            if (CombatValueFeatures.Core(card)) cores++;
            if (combat.Players.Count > 1) support += CombatValueFeatures.TransferableBlock(combat, seat,
                card, CombatValueFeatures.BlockPerGain(combat, seat, card));
        }
        state[56] = ready / 6f;
        state[57] = cores / 4f;
        var next = CombatValueFeatures.NextHand.Read(combat, player, actor);
        state[58] = next.Coverage;
        state[59] = (next.RetainedCount + next.RetainSlots) / 5f;
        state[60] = CombatValueFeatures.NextStars(combat, player, actor) / 8f;
        state[61] = CombatValueFeatures.ExpiringStrength(combat, seat) / 5f;
        state[62] = CombatValueFeatures.ExpiringDexterity(combat, seat) / 5f;
        state[63] = combat.Players.Count > 1 ? CombatValueFeatures.Log(support, 15) : 0;
    }

    internal static void WriteAction(CombatPredictionSimulator simulator, Player player,
        CardModel? card, PotionModel? potion, Creature? target, int energyCost, int starCost,
        PlanCardChoice? choice, Span<float> action, CombatPredictionSimulator? after = null) =>
        WriteDescriptor(simulator, player, card, potion, target, energyCost, starCost, choice, action, after, settled: false);

    // The schema-8 capture retains the raw action even when a child is available.
    // Only live same-action comparisons replace estimates with observed resources.
    internal static void WriteDescriptor(CombatPredictionSimulator simulator, Player player,
        CardModel? card, PotionModel? potion, Creature? target, int energyCost, int starCost,
        PlanCardChoice? choice, Span<float> action, CombatPredictionSimulator? after, bool settled)
    {
        if (action.Length != ActionWidth) throw new ArgumentException($"Expected {ActionWidth} action features.", nameof(action));
        if (card != null && potion != null) throw new ArgumentException("Ambiguous action.");
        action.Clear();
        var combat = (SimulatedCombatState)simulator.State.CombatState;
        // Costs and potion price belong to the actor. A targeted drink projects
        // the recipient's hand, even when that player owns no such potion.
        var actor = player;
        var beneficiary = target?.Player ?? actor;
        bool ally = beneficiary != actor;
        if (potion != null) player = beneficiary;
        var pc = simulator.State.GetPlayerCombatState(player);
        var hand = pc.Hand.Cards;
        if (card == null && potion == null)
        {
            // Signed opportunity costs distinguish ending with idle fuel
            // and a playable engine piece from a mandatory pass.
            int usable = 0, cores = 0, lost = 0, guard = 0;
            bool retain = combat.GetAmount<RetainHandPower>(player.Creature) > 0;
            bool bound = combat.ReadValueEngine(simulator, player.Creature).BoundSpent;
            for (int i = 0; i < hand.Count; i++)
            {
                var option = hand[i].Preview;
                if (!CombatValueFeatures.Affordable(pc, option, bound)) continue;
                usable++;
                if (CombatValueFeatures.Core(option)) cores++;
                if (option.LocalKeywords.Contains(CardKeyword.Unplayable)) continue;
                if (!CombatValueFeatures.Retained(option, retain)) lost++;
                guard += CombatValueFeatures.BlockPerGain(combat, player.Creature, option);
            }
            action[2] = -pc.Energy / 4f;
            action[3] = pc.Stars / 10f;
            action[4] = -cores / 4f;
            action[5] = -usable / 6f;
            action[23] = -1;
            float gap = CombatValueFeatures.Exposure(combat, simulator.State.GetCreature(player.Creature),
                CombatValueFeatures.Incoming(simulator, combat));
            action[25] = -pc.Energy / 4f;
            action[27] = -Math.Min(guard, gap) / 20f;
            action[31] = -(lost / 5f + CombatValueFeatures.ExpiringStrength(combat, player.Creature) / 5f
                + CombatValueFeatures.ExpiringDexterity(combat, player.Creature) / 5f);
            return;
        }
        var variables = card?.DynamicVars ?? potion!.DynamicVars;
        int Read(string key) => variables.TryGetValue(key, out var v) ? v.IntValue : 0;
        var seat = player.Creature;
        var effect = card == null ? null : CardChoiceSupport.NativeEffect(card);
        var exhaust = CombatValueFeatures.ExhaustWindow.Read(simulator, combat, player);
        int gain = card is ChargeBattery or Delay or Hegemony or Relax || card is ForgottenRitual && !exhaust.Active
            ? 0 : Math.Max(0, Read("Energy"));
        int stars = Math.Max(0, Read("Stars"));
        int energyAfter = Math.Max(0, pc.Energy - energyCost) + (ally && card != null ? 0 : gain);
        int starsAfter = Math.Max(0, pc.Stars - starCost) + (ally && card != null ? 0 : stars);
        action[25] = ((ally ? 0 : gain) - energyCost) / 4f;
        action[26] = ((ally ? 0 : stars) - starCost) / 8f;
        action[0] = energyCost / 3f;
        action[1] = starCost / 5f;
        action[2] = energyAfter / 4f;
        action[3] = starsAfter / 10f;

        // Local prices are an affordability hint. Exact playability and payment
        // still go through the normal legality and replay paths.
        int unlocked = 0, powers = 0, nonAttacks = 0, bonusBlock = 0;
        int blockEnergy = energyAfter;
        for (int i = 0; i < hand.Count; i++)
        {
            var other = hand[i].Preview;
            if (ReferenceEquals(other, card)) continue;
            if (other.Type != CardType.Attack) nonAttacks++;
            if (other.Type is CardType.Status or CardType.Curse) continue;
            int energy = other.EnergyCost.CostsX ? 0 : other.EnergyCost.GetWithModifiers(CostModifiers.Local);
            int price = other.HasStarCostX ? 0 : Math.Max(0, other.CurrentStarCost);
            if (energy < 0) continue;
            if (!settled && CombatValueFeatures.Core(other) && !other.LocalKeywords.Contains(CardKeyword.Unplayable) &&
                !Selected(pc, choice, i))
            {
                int known = energy <= pc.Energy && price <= pc.Stars ? 1 : 0;
                int funded = energy <= energyAfter && price <= starsAfter ? 1 : 0;
                action[30] += (funded - known) / 4f;
            }
            if (energy > energyAfter || price > starsAfter) continue;
            if (!exhaust.Active && other is EvilEye && card is not (FiendFire or SecondWind)
                && blockEnergy >= energy && !Selected(pc, choice, i))
            {
                bonusBlock += CombatValueFeatures.BlockPerGain(combat, seat, other);
                blockEnergy -= energy;
            }
            if (energy <= pc.Energy && price <= pc.Stars) continue;
            unlocked++;
            if (other.Type == CardType.Power) powers++;
        }
        int temporaryStrength = potion is FlexPotion || card is SetupStrike or Coordinate ? Read(nameof(StrengthPower)) : 0;
        int temporaryDexterity = potion is SpeedPotion || card is Anticipate or Fade ? Read(nameof(DexterityPower)) : 0;
        if (temporaryStrength > 0 || temporaryDexterity > 0)
        {
            int hp = 0;
            float threat = 0;
            var enemies = combat.Enemies;
            for (int i = 0; i < enemies.Count; i++)
            {
                var enemy = enemies[i];
                if (!simulator.State.IsHittable(enemy)) continue;
                var state = simulator.State.GetCreature(enemy);
                hp += state.CurrentHp + state.Block;
                threat += CombatValueFeatures.Threat(combat, enemy);
            }
            var receiver = beneficiary.Creature;
            var resources = simulator.State.GetPlayerCombatState(beneficiary);
            int cap = temporaryStrength > 0 ? hp :
                (int)CombatValueFeatures.Exposure(combat, simulator.State.GetCreature(receiver), threat);
            action[4] = CombatValueFeatures.Window(simulator, beneficiary,
                ally ? resources.Energy : energyAfter, ally ? resources.Stars : starsAfter, cap,
                combat.ReadValueEngine(simulator, receiver).BoundSpent, source: ally ? null : card,
                strengthBonus: temporaryStrength, dexterityBonus: temporaryDexterity) / 20f;
            action[22] = temporaryStrength > 0 ? 1 : -1;
        }

        // The parent descriptor sees an opportunity to trigger the first draw.
        // Once a subset is supplied its exact count (including zero) takes over.
        int otherCards = Math.Max(0, hand.Count - (card == null ? 0 : 1));
        int removed = choice?.Effect == PlanChoiceEffect.Exhaust ? choice.Cards.Count :
            potion is Ashwater ? (exhaust.Left > 0 && exhaust.Left <= otherCards ? exhaust.Left : Math.Min(1, otherCards)) :
            card is FiendFire ? otherCards : card is SecondWind ? nonAttacks :
            card is TrueGrit || effect == PlanChoiceEffect.Exhaust ? Math.Min(1, card is Cleanse ? pc.DrawPile.Cards.Count : otherCards) : 0;
        bool self = card is { IsDupe: false } && card.Type != CardType.Power && (card.ExhaustOnNextPlay ||
            card.LocalKeywords.Contains(CardKeyword.Exhaust) || card.Type == CardType.Skill && combat.GetAmount<CorruptionPower>(seat) > 0);
        int exhausted = removed + (self ? 1 : 0);
        action[5] = exhausted / 5f;
        action[17] = exhaust.Progress(exhausted);
        if (exhausted > 0 && (card is Cleanse || removed < otherCards)) action[13] = bonusBlock / 20f;

        int damage = card == null ? Math.Max(0, Read("Damage")) : CombatValueFeatures.Strike(card, pc);
        int hits = card == null ? 1 : card is FiendFire ? removed : CombatValueFeatures.Hits(card, pc.Energy, pc.Stars);
        float strike = damage == 0 ? 0 : Math.Max(0, damage +
            (card?.Type == CardType.Attack ? combat.GetAmount<StrengthPower>(player.Creature) : 0));
        if (card?.Type == CardType.Attack)
        {
            if (combat.GetAmount<DoubleDamagePower>(seat) > 0) strike *= 2f;
            if (combat.GetAmount<WeakPower>(seat) > 0) strike *= .75f;
            if (target != null && combat.GetAmount<VulnerablePower>(target) > 0) strike *= 1.5f;
        }
        float attack = hits * MathF.Floor(strike);
        bool generates = effect == PlanChoiceEffect.GenerateToHand || choice?.Effect == PlanChoiceEffect.GenerateToHand
            || potion != null && (PotionChoiceSupport.GeneratesCardChoice(potion) ||
                potion is CosmicConcoction or OrobicAcid or CunningPotion or PotOfGhouls);
        int cards = Math.Max(0, Read("Cards"));
        int shivs = card == null ? 0 : CardMechanismFacts.ImmediateShivSupply(card.Id.Entry, cards, Read("Shivs"));
        int discarded = choice?.Effect is PlanChoiceEffect.Discard or PlanChoiceEffect.DiscardAndDraw ? choice.Cards.Count : 0;
        int draw = generates || shivs > 0 ? 0 : card != null ? CombatValueFeatures.Draw(card, hand.Count) :
            potion is GamblersBrew ? discarded : cards;
        int fromDraw = card is Cleanse ? removed : 0;
        int room = Math.Max(0, combat.GetMaxHandSize(player) - otherCards + removed - fromDraw + discarded);
        int stock = pc.DrawPile.Cards.Count - fromDraw + pc.DiscardPile.Cards.Count + discarded;
        draw = combat.GetAmount<NoDrawPower>(seat) > 0 ? 0 :
            Math.Clamp(draw + exhaust.Draws(exhausted), 0, Math.Min(room, stock));
        int block = card == null ? Read("Block") : CombatValueFeatures.BlockPerGain(combat, seat, card);
        if (card is EvilEye && exhaust.Active) block *= 2;
        if (card is SecondWind) block *= removed;
        if (potion is Fortifier) block = 2 * simulator.State.GetCreature(seat).Block;
        action[6] = attack / 30f;
        action[7] = (block + exhausted * exhaust.Block) / 20f;
        action[8] = draw / 4f;
        action[11] = card?.Type == CardType.Power ? 1 : 0;
        int strength = temporaryStrength > 0 || potion is ShacklingPotion ? 0 : Read(nameof(StrengthPower));
        int dexterity = temporaryDexterity > 0 ? 0 : Read(nameof(DexterityPower));
        int focus = card is FocusedStrike or Hyperbeam ? 0 : Read(nameof(FocusPower));
        action[12] = (Read("Forge") + Read("Summon") + Read("Charge")) / 10f +
            (strength + dexterity + focus + Read(nameof(RitualPower))) / 4f;
        int vulnerable = card is Expose ? Read("Power") : Read(nameof(VulnerablePower));
        int weak = Read(nameof(WeakPower));
        if (potion is PotionOfBinding) (weak, vulnerable) = (vulnerable, weak);
        action[14] = vulnerable / 3f;
        action[16] = weak / 3f;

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
            action[15] = fraction >= 1 ? 1 : 0;
        }
        // 24..31: break/kill distance, net conversion, useful protection,
        // teammate benefit, newly affordable cores and the cost of passing.
        // Project the targeted outcome from the same frozen parent as training.
        bool area = (card == null ? potion!.TargetType : CombatPredictionSimulator.GetTargetType(combat, card))
            == TargetType.AllEnemies;
        if (!settled && attack > 0)
        {
            for (int i = 0; i < combat.Enemies.Count; i++)
            {
                var enemy = combat.Enemies[i];
                if ((!area && enemy != target) || !simulator.State.IsHittable(enemy)) continue;
                var body = simulator.State.GetCreature(enemy);
                int line = Math.Max(combat.GetAmount<PlowPower>(enemy), combat.GetAmount<ShriekPower>(enemy));
                int required = body.Block + Math.Max(1, body.CurrentHp - line);
                action[24] = Math.Max(action[24], Math.Min(1, attack / required));
            }
        }
        float transfer = ally && card != null ? CombatValueFeatures.TransferableBlock(combat, actor.Creature, card, block) : block;
        if ((!settled || ally || combat.Players.Count > 1) &&
            (block > 0 || transfer > 0 || exhausted * exhaust.Block > 0 || ally || weak > 0 || attack > 0 && combat.Players.Count > 1))
        {
            float incoming = CombatValueFeatures.Incoming(simulator, combat);
            var receiver = simulator.State.GetCreature(beneficiary.Creature);
            float exposure = CombatValueFeatures.Exposure(combat, receiver, incoming);
            float protectedHp = Math.Min(exposure, transfer + (ally ? 0 : exhausted * exhaust.Block));
            action[27] = protectedHp / 20f;
            if (ally)
            {
                float heal = Math.Min(receiver.MaxHp - receiver.CurrentHp,
                    Math.Max(0, Read("Heal")) + receiver.MaxHp * Math.Max(0, Read("HealPercent")) / 100f);
                action[28] = (protectedHp + heal) / 20f;
                action[29] = gain / 4f + stars / 8f + draw / 4f + action[4] + action[12];
            }
            if (combat.Players.Count > 1)
            {
                float reduced = 0;
                for (int i = 0; i < combat.Enemies.Count; i++)
                {
                    var e = combat.Enemies[i];
                    if (!simulator.State.GetCreature(e).IsAlive || e != target && !area) continue;
                    float threat = CombatValueFeatures.Threat(combat, e);
                    if (target == e && action[15] > 0) reduced += threat;
                    else if (weak > 0 && combat.GetAmount<WeakPower>(e) <= 0 && combat.GetAmount<ArtifactPower>(e) <= 0)
                        reduced += threat / 4;
                }
                float shared = !ally && block > 1 && combat.GetAmount<BeaconOfHopePower>(actor.Creature) > 0
                    ? block / 2 : 0;
                for (int i = 0; i < combat.Players.Count; i++)
                {
                    var member = combat.Players[i];
                    if (member == actor) continue;
                    var body = simulator.State.GetCreature(member.Creature);
                    if (!body.IsAlive) continue;
                    float gap = CombatValueFeatures.Exposure(combat, body, incoming);
                    float remaining = CombatValueFeatures.Exposure(combat, body, incoming - reduced);
                    action[28] += (gap - Math.Max(0, remaining - shared)) / 20f;
                }
            }
        }
        if (card is EnergySurge or Plot)
            for (int i = 0; i < combat.Players.Count; i++)
                if (combat.Players[i] != actor && simulator.State.GetCreature(combat.Players[i].Creature).IsAlive)
                    action[29] += card is EnergySurge ? gain / 4f : cards / 4f;
        if (potion != null)
        {
            action[18] = PotionPrice(combat, actor, potion) / 20f;
            action[23] = 1;
        }
        // Preserve the >=1 protection boundary for guaranteed power access.
        // Charge bottle price only against the speculative follow-up yield.
        action[19] = powers + (potion is PowerPotion ? 1 : 0)
            + .25f * (unlocked + draw) / (1 + action[18]);
        action[20] = draw > pc.DrawPile.Cards.Count - fromDraw ? 1 : 0;
        if (settled)
        {
            WriteSettledChoice(after ?? throw new ArgumentNullException(nameof(after)), action);
            return;
        }

        float quality = ChoiceQuality(choice, Revealed(after, player, choice));
        action[21] = choice?.Effect == PlanChoiceEffect.MoveToDrawTop || effect == PlanChoiceEffect.MoveToDrawTop
            ? .25f + quality : quality + (generates ? 1 : shivs / 3f);
    }

    // Matches ensemble_samples.settled_action. Schema 8 keeps the original action
    // and the full Value row separate so the pre-Fork prior stays reproducible.
    internal static void WriteSettledChoice(CombatPredictionSimulator child, Span<float> action)
    {
        Span<float> x = stackalloc float[CombatValueFeatures.Width];
        CombatValueFeatures.WriteChoiceResources(child, x);
        action[21] = x[61] + x[34] + x[45]; // Retained value, poison supply and powers.
        action[24] = x[44] - x[17];
        action[25] = x[44];
        action[26] = x[42];
        action[27] = x[9] - x[3];
        action[30] = x[45] + x[46];
        action[31] = x[35] * (1 - x[43]);
    }

    private static bool Selected(SimPlayerCombatState pc, PlanCardChoice? choice, int index)
    {
        if (choice is not { Effect: PlanChoiceEffect.Exhaust, SourcePile: PileType.Hand }) return false;
        var hand = pc.Hand.Cards;
        for (int i = 0; i < choice.Cards.Count; i++)
        {
            var token = choice.Cards[i];
            if (!CardChoiceSupport.MatchesToken(hand[index], token)) continue;
            int occurrence = token.SourceOccurrence;
            for (int j = 0; j < index; j++)
                if (CardChoiceSupport.MatchesToken(hand[j], token)) occurrence--;
            if (occurrence == 0) return true;
        }
        return false;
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
