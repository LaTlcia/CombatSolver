using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

// Choice v4. One suspended, immutable prompt. Project once, then subtract or add
// the selected cards without replaying actions, peeking at RNG or cloning models.
internal readonly ref struct CombatChoiceFeatures
{
    internal const int Width = 48;
    internal readonly record struct Option(float Value, float Trigger, float Damage, float Block, int Draw,
        float Delayed, int Energy, bool Affordable, bool Unique, bool Basic, bool Unwanted, bool Power, bool Retained)
    {
        internal int ConditionalBlock { get; init; }
        internal bool Core { get; init; }
        internal bool Poison { get; init; }
        internal bool Bindable { get; init; }
        internal float Weak { get; init; }
        internal float Growth { get; init; }
        internal float Yield { get; init; }
        internal float Immediate { get; init; }
        internal float Transfer { get; init; }
        internal bool NextCore { get; init; }
        internal bool Held { get; init; }
        internal bool Retainable { get; init; }
    }

    private readonly CardChoiceSpec spec;
    private readonly ReadOnlySpan<Option> options;
    private readonly Span<float> row;
    private readonly int hand, draw, energy, ownerStars, maxHand, discarded;
    private readonly bool canDraw, discard, remove, take, fromHand, top, puzzle, chains;
    private readonly float weakCap;
    private readonly bool setup, paradox, toolbox;
    private readonly float allyGap;
    private readonly int nextEnergy, nextStars, nextDraw;
    private readonly IReadOnlyList<PredictedCard> known;
    private readonly HandSummary initial;
    private readonly CombatValueFeatures.ExhaustWindow exhaust;

    private struct HandSummary
    {
        internal int Count, Draw, Redraws, Cost, Conditional, ConditionalCost, Poison, DrawSources, Core;
        internal int Retained, RetainedCore;
        internal float Value, Block, Weak, Transfer;
        internal void Add(Option option, int delta, int untilShuffle)
        {
            if (option.Held)
            {
                Retained += delta;
                if (option.NextCore) RetainedCore += delta;
            }
            if (!option.Affordable || option.Unwanted) return;
            Count += delta;
            Cost += delta * option.Energy;
            Value += delta * (option.Immediate + 8 * option.Growth);
            Block += delta * option.Block;
            Weak += delta * option.Weak;
            Transfer += delta * option.Transfer;
            if (option.Poison) Poison += delta;
            if (option.Draw > 0) DrawSources += delta;
            if (option.Core && option.Unique) Core += delta;
            Conditional += delta * option.ConditionalBlock;
            if (option.ConditionalBlock > 0) ConditionalCost += delta * option.Energy;
            Draw += delta * option.Draw;
            if (option.Draw > untilShuffle) Redraws += delta;
        }
    }

    // The teacher resolves tokens against the same pre-Fork options as the
    // online selector. Do not reconstruct the choice from the resulting hand.
    internal static float Write(CombatPredictionSimulator simulator, Player player, CardChoiceSpec spec,
        PlanCardChoice selection, Span<float> destination, TurnStartChoiceRequest? request = null)
    {
        var cards = new List<PredictedCard>(selection.Cards.Count);
        Resolve(spec, selection, cards);
        Span<Option> buffer = spec.Options.Count <= 96 ? stackalloc Option[spec.Options.Count] : new Option[spec.Options.Count];
        var prompt = new CombatChoiceFeatures(simulator, player, spec, buffer, destination, request);
        return prompt.Read(cards, out _, out _);
    }

    internal static void Resolve(CardChoiceSpec spec, PlanCardChoice selection, List<PredictedCard> cards)
    {
        cards.Clear();
        if (selection.Effect != spec.Effect || selection.SourcePile != spec.SourcePile)
            throw new InvalidDataException("Choice and source prompt disagree.");
        for (int i = 0; i < selection.Cards.Count; i++)
        {
            var token = selection.Cards[i];
            int index = token.OptionOccurrence;
            for (int j = 0; j < spec.Options.Count; j++)
            {
                var option = spec.Options[j];
                if (!CardChoiceSupport.MatchesToken(option, token) || index-- != 0) continue;
                if (cards.Contains(option)) throw new InvalidDataException("Repeated physical choice token.");
                cards.Add(option);
                break;
            }
            if (cards.Count != i + 1) throw new InvalidDataException("Missing physical choice token.");
        }
    }

    internal CombatChoiceFeatures(CombatPredictionSimulator sim, Player player, CardChoiceSpec prompt,
        Span<Option> slots, Span<float> features, TurnStartChoiceRequest? request = null)
    {
        if (features.Length != Width || slots.Length != prompt.Options.Count)
            throw new ArgumentException($"Expected {Width} features and one slot per physical option.");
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
        discarded = owner.DiscardPile.Cards.Count;
        maxHand = combat.GetMaxHandSize(player);
        exhaust = CombatValueFeatures.ExhaustWindow.Read(sim, combat, player);
        energy = owner.Energy;
        ownerStars = owner.Stars;
        canDraw = combat.GetAmount<NoDrawPower>(seat) == 0;
        discard = spec.Effect is PlanChoiceEffect.Discard or PlanChoiceEffect.DiscardAndDraw;
        remove = discard || spec.Effect is PlanChoiceEffect.Exhaust or PlanChoiceEffect.Transform;
        take = spec.Effect is PlanChoiceEffect.GenerateToHand or PlanChoiceEffect.MoveToHand or PlanChoiceEffect.MoveToHandFreeThisTurn;
        fromHand = spec.SourcePile == PileType.Hand;
        top = spec.Effect == PlanChoiceEffect.MoveToDrawTop;
        bool generated = spec.Effect == PlanChoiceEffect.GenerateToHand;
        // A parked multiplayer response may no longer be installed on the
        // simulator. Never borrow a different chooser's suspended request.
        if (request == null && combat.PendingTurnStartChoice is { } pending &&
            ReferenceEquals(pending.Spec?.Options, spec.Options) && pending.Effect == spec.Effect &&
            (pending.Chooser == null || pending.Chooser == player.NetId)) request = pending;
        setup = owner.Phase is PlayerTurnPhase.Start or PlayerTurnPhase.AutoPrePlay ||
            request?.Timing == PlanChoiceTiming.PlayerTurnStart;
        paradox = generated && request != null && request.SourceId == ModelDb.Relic<ChoicesParadox>().Id.Entry;
        toolbox = generated && request != null && request.SourceId == ModelDb.Relic<Toolbox>().Id.Entry;
        known = owner.DrawPile.Cards;
        nextEnergy = CombatValueFeatures.NextEnergy(combat, player);
        nextStars = CombatValueFeatures.NextStars(combat, player, owner);
        nextDraw = CombatValueFeatures.NextDraw(combat, player);
        bool keep = combat.GetAmount<RetainHandPower>(seat) > 0;
        bool free = spec.Effect == PlanChoiceEffect.MoveToHandFreeThisTurn || generated && FreeGeneration(sim, spec);
        float poison = 0, incoming = 0, singleWeak = 0, allWeak = 0;
        bool binding = combat.GetAmount<ChainsOfBindingPower>(seat) > 0;
        for (int i = 0; i < combat.Enemies.Count; i++)
        {
            var enemy = combat.Enemies[i];
            if (!sim.State.GetCreature(enemy).IsAlive) continue;
            poison += combat.GetAmount<PoisonPower>(enemy);
            float threat = CombatValueFeatures.Threat(combat, enemy);
            incoming += threat;
            if (threat > 0 && sim.State.IsHittable(enemy) && combat.GetAmount<WeakPower>(enemy) <= 0
                && combat.GetAmount<ArtifactPower>(enemy) <= 0)
            {
                allWeak += threat * .25f;
                singleWeak = Math.Max(singleWeak, threat * .25f);
            }
            if (top && !binding && enemy.Monster is { } monster && combat.GetAmount<ArtifactPower>(seat) <= 0
                && MonsterMoveEffects.DrawBindingTurns(monster, combat.GetPredictedMoveId(enemy)) > 0)
                binding = true;
        }
        allyGap = 0;
        for (int i = 0; i < combat.Players.Count; i++)
        {
            var ally = combat.Players[i];
            if (ally == player) continue;
            allyGap = Math.Max(allyGap,
                CombatValueFeatures.Exposure(combat, sim.State.GetCreature(ally.Creature), incoming));
        }
        float vulnerable = combat.GetAmount<VulnerablePower>(seat) > 0 ? 1.5f : 1f;
        incoming *= vulnerable;
        weakCap = allWeak * vulnerable;
        chains = top && binding;
        puzzle = top && canDraw && incoming > state.Block && incoming < state.Block + state.CurrentHp
            && combat.GetAmount<BufferPower>(seat) <= 0 && CardChoiceSupport.HasDamageDraw(sim, combat, player);

        // 0..11: prompt direction, resources, cycle, poison engine and block gap.
        row[0] = discard ? 1 : 0;
        row[1] = remove ? -1 : take ? 1 : 0;
        row[2] = top ? 1 : generated ? -1 : 0;
        row[3] = energy / 6f;
        row[4] = owner.Stars / 8f;
        row[5] = state.CurrentHp / (float)Math.Max(1, state.MaxHp);
        row[6] = draw / 20f;
        row[7] = hand / 10f;
        row[8] = owner.DiscardPile.Cards.Count / 20f;
        row[9] = accelerant + poison * (1 + accelerant) / 20f;
        row[10] = top ? (puzzle ? 1 : 0) + (chains ? 2 : 0) :
            spec.Effect == PlanChoiceEffect.Exhaust ? exhaust.Progress(1) :
            (engine.Triggers + engine.Generation + engine.Scaling + engine.Draw) / 6f;
        row[11] = Math.Max(0, incoming - state.Block) / 30f;

        for (int i = 0; i < slots.Length; i++)
            slots[i] = Describe(owner, spec.Options[i], accelerant, discard, engine.BoundSpent, combat, player,
                singleWeak * vulnerable, weakCap, free, chains, canDraw, keep, nextEnergy, nextStars);
        HandSummary summary = default;
        for (int i = 0; i < hand; i++)
        {
            var card = owner.Hand.Cards[i];
            int position = Index(spec, card);
            var option = position >= 0 ? slots[position] : Describe(owner, card, accelerant, false, engine.BoundSpent,
                combat, player, singleWeak * vulnerable, weakCap, false, false, canDraw, keep, nextEnergy, nextStars);
            summary.Add(option, 1, draw);
        }
        initial = summary;
    }

    // Only the matching reveal owns this discount. Turn-start generation and
    // paid offers must not inherit a previous potion's free play.
    private static bool FreeGeneration(CombatPredictionSimulator sim, CardChoiceSpec prompt)
    {
        var entry = sim.History.FindLatestCardGenerationOptions();
        if (entry == null || entry.Options.Count != prompt.Options.Count) return false;
        for (int i = 0; i < entry.Options.Count; i++)
            if (!ReferenceEquals(entry.Options[i], prompt.Options[i])) return false;
        return entry.Trace?.Source is Abundance or Discovery or Splash ||
            entry.Trace?.Source is PotionModel potion && PotionChoiceSupport.GeneratesCardChoice(potion);
    }

    private static int Index(CardChoiceSpec spec, PredictedCard card)
    {
        for (int i = 0; i < spec.Options.Count; i++)
            if (ReferenceEquals(spec.Options[i], card)) return i;
        return -1;
    }

    private static Option Describe(SimPlayerCombatState owner, PredictedCard option, int accelerant, bool discard,
        bool boundSpent, SimulatedCombatState combat, Player player, float singleWeak, float allWeak,
        bool free, bool chains, bool canDraw, bool keep, int nextEnergy, int nextStars)
    {
        var card = option.Preview;
        var vars = card.DynamicVars;
        int Amount(string id) => vars.TryGetValue(id, out var v) ? Math.Max(0, v.IntValue) : 0;
        int damage = CombatValueFeatures.Strike(card, owner);
        if (damage > 0 && card.Type == CardType.Attack)
        {
            damage = Math.Max(0, damage + combat.GetAmount<StrengthPower>(player.Creature));
            if (combat.GetAmount<DoubleDamagePower>(player.Creature) > 0) damage *= 2;
            if (combat.GetAmount<WeakPower>(player.Creature) > 0) damage = damage * 3 / 4;
        }
        float strike = (float)damage * CombatValueFeatures.Hits(card, owner.Energy, owner.Stars);
        float delayed = IlsDamageWindow.Poison(Amount(nameof(PoisonPower)), accelerant, 3)
            + (float)Amount(nameof(DoomPower)) + 2f * Amount("Demise");
        int draw = CombatValueFeatures.Draw(card, owner.Hand.Cards.Count);
        int cost = card.EnergyCost.CostsX ? owner.Energy : card.EnergyCost.GetWithModifiers(CostModifiers.Local);
        int block = CombatValueFeatures.BlockPerGain(combat, player.Creature, card);
        float weak = Amount(nameof(WeakPower)) > 0 ? CombatPredictionSimulator.GetTargetType(combat, card) switch
        {
            TargetType.AllEnemies => allWeak,
            TargetType.AnyEnemy => singleWeak,
            _ => 0
        } : 0;
        bool blocked = card.LocalKeywords.Contains(CardKeyword.Unplayable) || card.Affliction is Smog;
        bool affordable = !blocked && (free && !(boundSpent && card.Affliction is Bound) ||
            CombatValueFeatures.Affordable(owner, card, boundSpent));
        float growth = 0;
        if (card.Type == CardType.Power && PowerCardValuationModels.Registry.TryGetCommitmentDescriptor(
            card.Id.Entry, out var descriptor))
            growth = .25f + (int)descriptor.Priority * .25f;
        float direct = strike + block + weak + 5 * Amount("Energy") + 2 * Amount("Stars");
        bool core = CombatValueFeatures.Core(card);
        var result = CardChoiceSupport.DescribeOption(owner, option, accelerant, discard, strike, delayed, cost, draw,
            block, affordable);
        return result with
        {
            Energy = free && !card.EnergyCost.CostsX ? 0 : result.Energy,
            Unwanted = result.Unwanted || blocked && !card.IsSlyThisTurn,
            Growth = growth,
            Yield = direct + delayed + 4 * draw,
            Immediate = direct + (canDraw ? 4 * draw : 0),
            Weak = weak,
            Poison = Amount(nameof(PoisonPower)) > 0,
            Bindable = chains && CanonicalModels.Affliction<Bound>().CanAfflict(card),
            ConditionalBlock = card is EvilEye ? block : 0,
            Core = core || draw > 0 || weak > 0,
            Transfer = combat.Players.Count > 1 ? CombatValueFeatures.TransferableBlock(combat, player.Creature, card, block) : 0,
            NextCore = core && CombatValueFeatures.CanFund(card, nextEnergy, nextStars),
            Held = CombatValueFeatures.Retained(card, keep),
            Retainable = !card.LocalKeywords.Contains(CardKeyword.Ethereal) && !card.HasTurnEndInHandEffect,
        };
    }

    internal float Read(IReadOnlyList<PredictedCard> cards, out float filter, out float cycle)
    {
        var post = initial;
        row[12..].Clear();
        // 32..39 are prompt facts, including an empty legal selection.
        row[32] = setup ? 1 : 0;
        row[33] = paradox ? 1 : 0;
        row[34] = toolbox ? 1 : 0;
        row[35] = discard ? spec.Effect == PlanChoiceEffect.DiscardAndDraw ? 1 : .5f : 0;
        row[36] = top ? 1 : 0;
        row[37] = spec.Effect == PlanChoiceEffect.GenerateToHand ? 1 : 0;
        row[38] = spec.Effect == PlanChoiceEffect.Exhaust ? 1 : 0;
        row[39] = spec.Effect == PlanChoiceEffect.ApplyRetain ? 1 : 0;
        // 12..23: values of the exact selected cards, including their scarcity.
        row[16] = cards.Count / 5f;
        float ready = 0, unavailable = 0, trigger = 0, thinning = 0;
        float immediate = 0, future = 0, bound = 0, growth = 0;
        int added = 0;
        filter = 0;
        for (int i = 0; i < cards.Count; i++)
        {
            int index = Index(spec, cards[i]);
            if (index < 0) throw new InvalidOperationException("Selection outside captured prompt.");
            var option = options[index];
            float value = option.Value / 32;
            float access = option.Yield / 32 + .5f * option.Growth;
            if (option.Unwanted) access = -.5f;
            future += access;
            if (option.Bindable) bound += access;
            if (option.Affordable && !option.Unwanted)
            {
                immediate += option.Immediate / 32;
                growth += option.Growth;
            }
            row[12] += value;
            thinning += option.Unwanted ? 1 : option.Core || option.Retained
                ? -Math.Max(.5f, value) * (option.Unique ? 2 : 1) : option.Basic ? .35f : -value;
            row[14] += option.Damage / 24;
            row[15] += (option.Block + option.Weak) / 16;
            row[17] += option.Draw / 5f;
            row[18] += option.Delayed / 32;
            row[19] += option.Unique ? value : 0;
            row[20] += option.Unwanted ? 1 : 0;
            row[21] += option.Power ? .5f + option.Growth : 0;
            row[22] += option.Retained || spec.Effect == PlanChoiceEffect.ApplyRetain ? value : 0;
            trigger += option.Trigger / 16;
            if (option.Affordable) ready += value;
            else unavailable += value;
            filter += (option.Unwanted ? 1 : 0) + (option.Basic ? .4f : 0) + (option.Unique ? 0 : .4f);
            if (fromHand && (remove || top)) post.Add(option, -1, draw);
            else if (take && !fromHand && hand + added < maxHand)
            {
                post.Add(option, 1, draw);
                added++;
            }
            else if (fromHand && spec.Effect == PlanChoiceEffect.ApplyRetain && !option.Held && option.Retainable)
            {
                post.Retained++;
                if (option.NextCore) post.RetainedCore++;
            }
            if (option.Held) row[43] += .25f;
        }
        row[23] = discard && fromHand
            ? 2 * trigger - ready - .5f * row[19] - .2f * unavailable : CardChoiceSupport.SelectionPriority(spec, cards);

        // 24..31: estimated post-selection hand, without assuming the shuffle
        // will draw any particular card. Only pay synergy for available cards.
        int delta = fromHand && (remove || top) ? -cards.Count : added;
        int removed = spec.Effect == PlanChoiceEffect.Exhaust ? cards.Count : 0;
        int drawLeft = draw - (spec.SourcePile == PileType.Draw ? removed : 0);
        int stock = drawLeft + discarded + (discard && fromHand ? cards.Count : 0);
        int redraw = canDraw ? Math.Min(Math.Min(stock, Math.Max(0, maxHand - hand - delta)),
            spec.Effect == PlanChoiceEffect.DiscardAndDraw ? cards.Count : exhaust.Draws(removed)) : 0;
        bool shuffle = discard && fromHand && canDraw && (post.Redraws > 0 || redraw > draw);
        row[13] = removed > 0 ? redraw / 4f : 0;
        row[24] = (.5f * ready + immediate) * (delta < 0 ? -1 : delta > 0 ? 1 : 0);
        // A potential draw from several mutually exclusive plays is not a
        // guaranteed shuffle. Keep its magnitude separate in feature 27.
        row[25] = removed > 0 ? exhaust.Progress(removed) :
            discard && fromHand ? (shuffle ? unavailable : unavailable / (2f + draw)) :
            take && added > 0 ? growth : 0;
        float extraBlock = (exhaust.Active || removed > 0) ? post.Conditional *
            (post.ConditionalCost <= energy ? 1 : energy / (float)post.ConditionalCost) : 0;
        row[26] = !exhaust.Active && removed > 0 ? extraBlock / 20f : 0;
        row[27] = canDraw ? (post.Draw + redraw) / 6f : 0;
        row[28] = Math.Min(row[11], (post.Block + Math.Min(weakCap, post.Weak) +
            extraBlock + removed * exhaust.Block) / 30f);
        // A set can lose its last playable source even when each copy alone
        // looks replaceable. The presence bonuses saturate after one source.
        row[29] = post.Value / 64 + .25f * post.Core + (post.Poison > 0 ? .5f : 0)
            + (canDraw && post.DrawSources > 0 ? .25f : 0);
        // Exhausted cards leave the next cycle. Discards rejoin the pool, so
        // discount temporary filtering as a redraw approaches.
        float proximity = 1f / (1 + Math.Max(0, drawLeft - redraw));
        row[30] = removed > 0 ? thinning * proximity :
            discard && fromHand ? thinning * (1 - .75f * proximity) :
            spec.Effect == PlanChoiceEffect.ApplyRetain ? future : 0;
        if (top)
        {
            // A player-side draw spends a play; the first unblocked hit can
            // draw on the enemy side, before Chains checks the next hand.
            bool now = canDraw && post.DrawSources > 0;
            row[25] = now ? immediate + growth + row[18] : puzzle ? future : 0;
            row[30] = now || puzzle ? 0 : future - .5f * bound;
        }
        row[31] = post.Count * (post.Cost <= energy ? 1 : energy / (float)post.Cost) / 6;
        // 40..47 carry only the known prefix across a draw or discard.
        // A newly placed top card displaces the last known card, and an
        // immediate redraw cannot be counted a second time next turn.
        int capacity = Math.Min(nextDraw, Math.Max(0, maxHand - post.Retained));
        int nextCores = post.RetainedCore, drawnCores = 0, depth = 0;
        int immediateDraw = top && puzzle ? 1 : redraw;
        if (top)
            for (int i = 0; i < cards.Count && depth < capacity + immediateDraw; i++)
            {
                var option = options[Index(spec, cards[i])];
                if (depth++ < immediateDraw)
                {
                    if (option.Affordable && option.Core) drawnCores++;
                }
                else if (option.NextCore) nextCores++;
            }
        for (int i = 0; i < known.Count && depth < capacity + immediateDraw; i++)
        {
            var item = known[i];
            if (spec.SourcePile == PileType.Draw && (remove || take || top) && cards.Contains(item)) continue;
            var preview = item.Preview;
            bool now = depth++ < immediateDraw;
            if (!CombatValueFeatures.Core(preview)) continue;
            if (now)
            {
                if (CombatValueFeatures.CanFund(preview, energy, ownerStars)) drawnCores++;
            }
            else if (CombatValueFeatures.CanFund(preview, nextEnergy, nextStars)) nextCores++;
        }
        row[40] = post.Retained / 5f;
        row[41] = nextCores / 4f;
        row[42] = discard && fromHand ? trigger : 0;
        row[44] = CombatValueFeatures.Log(allyGap, 15);
        row[45] = Math.Min(allyGap, post.Transfer + Math.Min(weakCap, post.Weak)) / 20f;
        row[46] = drawnCores / 4f;
        row[47] = (maxHand - hand - delta - redraw) / 10f;
        cycle = shuffle ? unavailable - ready : -row[17];
        if (!remove) { filter = -filter; cycle = -cycle; }
        return row[23];
    }
}
