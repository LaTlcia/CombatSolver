using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;

namespace CombatSolver;

internal static partial class CardChoiceSupport
{
    internal const int ChoiceFeatureCount = CombatChoiceFeatures.Width;
    internal delegate float ChoiceScorer(ReadOnlySpan<float> features);
    internal readonly record struct ChoiceWindow(CombatPredictionSimulator Simulator, Player Player,
        int Width, ChoiceScorer? Scorer, Dictionary<IReadOnlyList<PlanCardToken>, float>? Routed = null,
        bool PotionSubset = false);

    // Exact routing is never narrowed. Even a reveal with only two answers
    // needs a conditional prior, independent of the widening visit counter.
    internal static bool ScoreFullRoute(CardChoiceSpec spec) => spec.MaxCount == 1 &&
        !spec.IsImplicitAllSelection && !spec.PreserveOrderedRoutingResidues &&
        spec.Effect is PlanChoiceEffect.GenerateToHand or PlanChoiceEffect.MoveToDrawTop
            or PlanChoiceEffect.MoveToHand or PlanChoiceEffect.MoveToHandFreeThisTurn;

    internal static bool CanRank(CardChoiceSpec spec) =>
        !spec.IsImplicitAllSelection && !spec.PreserveOrderedRoutingResidues
        && spec.SourcePile is PileType.Hand or PileType.Draw or PileType.Discard or PileType.Exhaust
        && (spec.Effect is PlanChoiceEffect.Discard or PlanChoiceEffect.DiscardAndDraw or PlanChoiceEffect.ApplyRetain
            || spec.MaxCount > 1 && spec.Effect is PlanChoiceEffect.MoveToHand or PlanChoiceEffect.MoveToHandFreeThisTurn
                or PlanChoiceEffect.MoveToDrawTop or PlanChoiceEffect.Exhaust or PlanChoiceEffect.Transform);

    internal static float SelectionPriority(CardChoiceSpec spec, IReadOnlyList<PredictedCard> cards)
        => (float)ChoicePriority(spec, cards) / 32;

    internal static CombatChoiceFeatures.Option DescribeOption(SimPlayerCombatState owner, PredictedCard option,
        int accelerant, bool discard, float strike, float delayed, int cost, int draw, int block, bool affordable)
    {
        var card = option.Preview;
        return new((float)DiscardLoss(card, accelerant),
            discard && card.IsSlyThisTurn ? (float)DiscardTriggerValue(option) : 0, strike, block, draw,
            delayed, Math.Max(0, cost), affordable, IsOnlyCopy(owner, option),
            BasicCardRemovalValue(card) != null, card.Type is CardType.Curse or CardType.Status,
            card.Type == CardType.Power, card._hasSingleTurnRetain || card.LocalKeywords.Contains(CardKeyword.Retain));
    }

    private readonly record struct ChoiceRank(float Keep, float Filter, float Cycle);

    private static void AdmitCombinations(ChoiceWindow window, CardChoiceSpec spec,
        List<IReadOnlyList<PredictedCard>> candidates, Span<float> scores = default, int semanticCount = int.MaxValue)
    {
        Span<CombatChoiceFeatures.Option> options = spec.Options.Count <= 96
            ? stackalloc CombatChoiceFeatures.Option[spec.Options.Count] : new CombatChoiceFeatures.Option[spec.Options.Count];
        Span<float> row = stackalloc float[ChoiceFeatureCount];
        var features = new CombatChoiceFeatures(window.Simulator, window.Player, spec, options, row);
        Span<ChoiceRank> ranks = candidates.Count <= 128
            ? stackalloc ChoiceRank[candidates.Count] : new ChoiceRank[candidates.Count];
        using var batch = new CombatChoiceGuidance.Batch(window.Scorer == CombatChoiceGuidance.Bias ? candidates.Count : 0);
        for (int i = 0; i < candidates.Count; i++)
        {
            float keep = features.Read(candidates[i], out float filter, out float cycle);
            if (batch.Enabled) batch.Add(i, row);
            float model = batch.Enabled ? 0 : window.Scorer?.Invoke(row) ?? 0;
            if (!float.IsFinite(model)) throw new InvalidOperationException("Non-finite choice prior.");
            // Discard already prices Sly, affordability and scarcity in row 23.
            // Exhaust also loses future access to selected cards. Charge the
            // visible marginal value, especially unique or retained resources,
            // without changing the teacher's input or the legal choice set.
            if (window.PotionSubset && spec.Effect == PlanChoiceEffect.Exhaust)
                keep -= .5f * (row[12] + row[19] + row[22]);
            ranks[i] = new(keep + model, filter, cycle);
        }
        ReadOnlySpan<float> predictions = batch.Enabled ? batch.Score(candidates.Count) : [];
        for (int i = 0; i < candidates.Count; i++)
        {
            var rank = ranks[i];
            float score = rank.Keep + (batch.Enabled ? predictions[i] : 0);
            ranks[i] = new(score, score + rank.Filter, score + rank.Cycle);
            if (!scores.IsEmpty) scores[i] = score;
        }
        if (window.Width >= candidates.Count) return;

        // A stable ranking for all widths. Include the legal pass when present,
        // then interleave the best retention, low-value removal and redraw lines.
        Span<int> picked = stackalloc int[window.Width];
        int taken = 0;
        for (int i = 0; i < candidates.Count; i++)
            if (candidates[i].Count == 0) { picked[taken++] = i; break; }
        while (taken < picked.Length)
        {
            int best = -1;
            float score = float.NegativeInfinity;
            // Physical supplements are attached to a semantic selection.
            // Never let a duplicate displace a distinct answer or precede its canonical.
            int limit = taken < semanticCount ? Math.Min(semanticCount, ranks.Length) : ranks.Length;
            for (int i = 0; i < limit; i++)
            {
                if (picked[..taken].Contains(i)) continue;
                float next = (taken % 3) switch { 0 => ranks[i].Keep, 1 => ranks[i].Filter, _ => ranks[i].Cycle };
                if (next > score) { best = i; score = next; }
            }
            picked[taken++] = best;
        }
        picked.Sort();
        for (int i = 0; i < taken; i++)
        {
            candidates[i] = candidates[picked[i]];
            if (!scores.IsEmpty) scores[i] = ranks[picked[i]].Keep;
        }
        candidates.RemoveRange(taken, candidates.Count - taken);
    }
}
