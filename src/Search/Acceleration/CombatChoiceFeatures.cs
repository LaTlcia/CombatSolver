using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

// One suspended, immutable prompt. Project options once, then subtract or add
// the selected cards without replaying actions, peeking at RNG or cloning models.
internal readonly ref struct CombatChoiceFeatures
{
    internal const int Width = 32;
    internal readonly record struct Option(float Value, float Trigger, float Damage, float Block, int Draw,
        float Delayed, int Energy, bool Affordable, bool Unique, bool Basic, bool Unwanted, bool Power, bool Retained);

    private readonly CardChoiceSpec spec;
    private readonly ReadOnlySpan<Option> options;
    private readonly Span<float> row;
    private readonly int hand, draw, energy;
    private readonly bool canDraw, discard, remove, take, fromHand;
    private readonly HandSummary initial;

    private struct HandSummary
    {
        internal int Count, Draw, Redraws, Cost;
        internal float Value, Block;
        internal void Add(Option option, int delta, int untilShuffle)
        {
            if (!option.Affordable || option.Unwanted) return;
            Count += delta;
            Cost += delta * option.Energy;
            Value += delta * option.Value;
            Block += delta * option.Block;
            Draw += delta * option.Draw;
            if (option.Draw > untilShuffle) Redraws += delta;
        }
    }

    // The teacher resolves tokens against the same pre-Fork options as the
    // online selector. Do not reconstruct the choice from the resulting hand.
    internal static float Write(CombatPredictionSimulator simulator, Player player, CardChoiceSpec spec,
        PlanCardChoice selection, Span<float> destination)
    {
        if (selection.Effect != spec.Effect || selection.SourcePile != spec.SourcePile)
            throw new InvalidDataException("Choice and source prompt disagree.");
        var cards = new PredictedCard[selection.Cards.Count];
        for (int i = 0; i < cards.Length; i++)
        {
            var token = selection.Cards[i];
            int index = token.OptionOccurrence;
            for (int j = 0; j < spec.Options.Count; j++)
            {
                var option = spec.Options[j];
                if (!CardChoiceSupport.MatchesToken(option, token) || index-- != 0) continue;
                cards[i] = option;
                break;
            }
            if (cards[i] == null || Array.IndexOf(cards, cards[i], 0, i) >= 0)
                throw new InvalidDataException("Missing or repeated physical choice token.");
        }
        Span<Option> buffer = spec.Options.Count <= 96 ? stackalloc Option[spec.Options.Count] : new Option[spec.Options.Count];
        var prompt = new CombatChoiceFeatures(simulator, player, spec, buffer, destination);
        return prompt.Read(cards, out _, out _);
    }

    internal CombatChoiceFeatures(CombatPredictionSimulator sim, Player player, CardChoiceSpec prompt,
        Span<Option> slots, Span<float> features)
    {
        if (features.Length != Width || slots.Length != prompt.Options.Count)
            throw new ArgumentException("Expected 32 features and one slot per physical option.");
        var owner = sim.State.GetPlayerCombatState(player);
        var combat = (SimulatedCombatState)sim.State.CombatState;
        var seat = player.Creature;
        var state = sim.State.GetCreature(seat);
        var engine = combat.ReadValueEngine(sim, seat);
        int accelerant = CombatValueFeatures.ExtraTicks(sim, combat);
        spec = prompt;
        options = slots;
        row = features;
        hand = owner.Hand.Cards.Count;
        draw = owner.DrawPile.Cards.Count;
        energy = owner.Energy;
        canDraw = combat.GetAmount<NoDrawPower>(seat) == 0;
        discard = spec.Effect is PlanChoiceEffect.Discard or PlanChoiceEffect.DiscardAndDraw;
        remove = discard || spec.Effect is PlanChoiceEffect.Exhaust or PlanChoiceEffect.Transform;
        take = spec.Effect is PlanChoiceEffect.GenerateToHand or PlanChoiceEffect.MoveToHand or PlanChoiceEffect.MoveToHandFreeThisTurn;
        fromHand = spec.SourcePile == PileType.Hand;
        float poison = 0, incoming = 0;
        for (int i = 0; i < combat.Enemies.Count; i++)
        {
            var enemy = combat.Enemies[i];
            if (!sim.State.GetCreature(enemy).IsAlive) continue;
            poison += combat.GetAmount<PoisonPower>(enemy);
            incoming += CombatValueFeatures.Threat(combat, enemy);
        }
        if (combat.GetAmount<VulnerablePower>(seat) > 0) incoming *= 1.5f;

        // 0..11: prompt direction, resources, cycle, poison engine and block gap.
        row[0] = discard ? 1 : 0;
        row[1] = remove ? -1 : take ? 1 : 0;
        row[2] = spec.Effect == PlanChoiceEffect.MoveToDrawTop ? 1 : 0;
        row[3] = energy / 6f;
        row[4] = owner.Stars / 8f;
        row[5] = state.CurrentHp / (float)Math.Max(1, state.MaxHp);
        row[6] = draw / 20f;
        row[7] = hand / 10f;
        row[8] = owner.DiscardPile.Cards.Count / 20f;
        row[9] = accelerant + poison * (1 + accelerant) / 20f;
        row[10] = (engine.Triggers + engine.Generation + engine.Scaling + engine.Draw) / 6f;
        row[11] = Math.Max(0, incoming - state.Block) / 30f;

        for (int i = 0; i < slots.Length; i++)
            slots[i] = Describe(owner, spec.Options[i], accelerant, discard, engine.BoundSpent);
        HandSummary summary = default;
        for (int i = 0; i < hand; i++)
        {
            var card = owner.Hand.Cards[i];
            int position = Index(spec, card);
            var option = position >= 0 ? slots[position] : Describe(owner, card, accelerant, false, engine.BoundSpent);
            summary.Add(option, 1, draw);
        }
        initial = summary;
    }

    private static int Index(CardChoiceSpec spec, PredictedCard card)
    {
        for (int i = 0; i < spec.Options.Count; i++)
            if (ReferenceEquals(spec.Options[i], card)) return i;
        return -1;
    }

    private static Option Describe(SimPlayerCombatState owner, PredictedCard option, int accelerant, bool discard, bool boundSpent)
    {
        var card = option.Preview;
        var vars = card.DynamicVars;
        int Amount(string id) => vars.TryGetValue(id, out var v) ? Math.Max(0, v.IntValue) : 0;
        int damage = CombatValueFeatures.Strike(card, owner);
        float strike = (float)damage * Math.Max(1, CardMechanismFacts.AttackHits(card.Id.Entry, Amount("Repeat")));
        float delayed = IlsDamageWindow.Poison(Amount(nameof(PoisonPower)), accelerant, 3)
            + (float)Amount(nameof(DoomPower)) + 2f * Amount("Demise");
        int draw = CombatValueFeatures.Draw(card, owner.Hand.Cards.Count);
        int cost = card.EnergyCost.CostsX ? owner.Energy : card.EnergyCost.GetWithModifiers(CostModifiers.Local);
        return CardChoiceSupport.DescribeOption(owner, option, accelerant, discard, strike, delayed, cost, draw,
            Amount("Block"), CombatValueFeatures.Affordable(owner, card, boundSpent));
    }

    internal float Read(IReadOnlyList<PredictedCard> cards, out float filter, out float cycle)
    {
        var post = initial;
        row[12..].Clear();
        // 12..23: values of the exact selected cards, including their scarcity.
        row[16] = cards.Count / 5f;
        float ready = 0, unavailable = 0, trigger = 0;
        filter = 0;
        for (int i = 0; i < cards.Count; i++)
        {
            int index = Index(spec, cards[i]);
            if (index < 0) throw new InvalidOperationException("Selection outside captured prompt.");
            var option = options[index];
            float value = option.Value / 32;
            row[12] += value;
            row[13] = Math.Max(row[13], value);
            row[14] += option.Damage / 24;
            row[15] += option.Block / 16;
            row[17] += option.Draw / 5f;
            row[18] += option.Delayed / 32;
            row[19] += option.Unique ? value : 0;
            row[20] += option.Unwanted ? 1 : 0;
            row[21] += option.Power ? 1 : 0;
            row[22] += option.Retained || spec.Effect == PlanChoiceEffect.ApplyRetain ? value : 0;
            trigger += option.Trigger / 16;
            if (option.Affordable) ready += value;
            else unavailable += value;
            filter += (option.Unwanted ? 1 : 0) + (option.Basic ? .4f : 0) + (option.Unique ? 0 : .4f);
            if (fromHand && (remove || spec.Effect == PlanChoiceEffect.MoveToDrawTop)) post.Add(option, -1, draw);
            else if (take && !fromHand)
                post.Add(spec.Effect == PlanChoiceEffect.MoveToHandFreeThisTurn
                    ? option with { Affordable = true, Energy = 0 } : option, 1, draw);
        }
        row[23] = discard && fromHand
            ? 2 * trigger - ready - .5f * row[19] - .2f * unavailable : CardChoiceSupport.SelectionPriority(spec, cards);

        // 24..31: estimated post-selection hand, without assuming the shuffle
        // will draw any particular card. Only pay synergy for available cards.
        int redraw = canDraw && spec.Effect == PlanChoiceEffect.DiscardAndDraw ? cards.Count : 0;
        bool shuffle = discard && fromHand && canDraw && (post.Redraws > 0 || redraw > draw);
        int delta = fromHand && (remove || spec.Effect == PlanChoiceEffect.MoveToDrawTop) ? -cards.Count
            : take && !fromHand ? cards.Count : 0;
        row[24] = ready * (delta < 0 ? -1 : delta > 0 ? 1 : 0);
        // A potential draw from several mutually exclusive plays is not a
        // guaranteed shuffle. Keep its magnitude separate in feature 27.
        row[25] = !discard || !fromHand ? 0 : shuffle ? unavailable : unavailable / (2f + draw);
        row[26] = Math.Clamp(10 - hand - delta - redraw, 0, 10) / 10f;
        row[27] = canDraw ? (post.Draw + redraw) / 6f : 0;
        row[28] = Math.Min(row[11], post.Block / 30f);
        row[29] = post.Value / 64;
        row[30] = post.Count / 6f;
        row[31] = post.Count * (post.Cost <= energy ? 1 : energy / (float)post.Cost) / 6;
        cycle = shuffle ? unavailable - ready : -row[17];
        if (!remove) { filter = -filter; cycle = -cycle; }
        return row[23];
    }
}
