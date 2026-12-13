using System.Buffers;
using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Players;

namespace CombatSolver;

internal static class CombatChoiceGuidance
{
    // Configured by an offline experiment before starting any lanes.
    internal static bool DisableForEvaluation { get; set; }

    internal static float Bias(ReadOnlySpan<float> features)
    {
        float score = CombatChoiceNetwork.Score(features);
        return Normalize(score);
    }

    private static float Normalize(float score) => score / (1 + MathF.Abs(score));

    // One rental per built-in prompt. Custom evaluators still observe the
    // original synchronous callback order and never borrow this storage.
    internal readonly ref struct Batch(int capacity)
    {
        private readonly float[]? storage = capacity == 0 ? null :
            ArrayPool<float>.Shared.Rent(checked(capacity * (CombatChoiceFeatures.Width + 1)));
        internal bool Enabled => storage != null;
        internal void Add(int index, ReadOnlySpan<float> row) =>
            row.CopyTo(storage.AsSpan(index * CombatChoiceFeatures.Width, CombatChoiceFeatures.Width));

        internal ReadOnlySpan<float> Score(int count, bool raw = false)
        {
            int width = checked(count * CombatChoiceFeatures.Width);
            Span<float> scores = storage.AsSpan(width, count);
            CombatChoiceNetwork.ScoreBatch(storage.AsSpan(0, width), scores);
            if (!raw)
                for (int i = 0; i < scores.Length; i++) scores[i] = Normalize(scores[i]);
            return scores;
        }

        public void Dispose()
        {
            if (storage != null) ArrayPool<float>.Shared.Return(storage);
        }
    }

    internal static void ScorePrompt(CombatPredictionSimulator simulator, Player player, CardChoiceSpec spec,
        IReadOnlyList<PlanCardChoice> choices, Span<float> scores, TurnStartChoiceRequest? request = null,
        bool raw = false)
    {
        if (scores.Length != choices.Count) throw new ArgumentException("Expected one score per selection.");
        if (DisableForEvaluation || scores.IsEmpty) { scores.Clear(); return; }
        Span<CombatChoiceFeatures.Option> options = spec.Options.Count <= 96
            ? stackalloc CombatChoiceFeatures.Option[spec.Options.Count] : new CombatChoiceFeatures.Option[spec.Options.Count];
        Span<float> row = stackalloc float[CombatChoiceFeatures.Width];
        var prompt = new CombatChoiceFeatures(simulator, player, spec, options, row, request);
        var cards = new List<PredictedCard>(Math.Min(spec.Options.Count, spec.MaxCount));
        using var batch = new Batch(choices.Count);
        for (int i = 0; i < choices.Count; i++)
        {
            CombatChoiceFeatures.Resolve(spec, choices[i], cards);
            prompt.Read(cards, out _, out _);
            batch.Add(i, row);
        }
        batch.Score(choices.Count, raw).CopyTo(scores);
    }

    internal static IReadOnlyList<PlanCardChoice>? SelectTeam(CombatPredictionSimulator sim, ulong chooser,
        CardChoiceSpec spec, SolverDisplayNames names, TeamSearchOptions options, int visit,
        Dictionary<IReadOnlyList<PlanCardToken>, float> scores, out int offered)
    {
        offered = 0;
        if (DisableForEvaluation || spec.IsImplicitAllSelection || spec.PreserveOrderedRoutingResidues
            || spec.Options.Count <= 1 || !(CardChoiceSupport.CanRank(spec) || CardChoiceSupport.ScoreFullRoute(spec)
                || spec.Effect == PlanChoiceEffect.Exhaust)) return null;
        var player = sim.State.Players.Single(p => p.NetId == chooser);
        int width = visit switch { 0 => 4, 1 => 8, _ => int.MaxValue };
        scores.Clear();
        var choices = CardChoiceSupport.BuildChoices(spec, names, options.MaxPileChoices, options.MaxHandChoices,
            new CardChoiceSupport.ChoiceWindow(sim, player, width, Bias, scores, PotionSubset: true), out offered);
        if (choices.Count <= 1 || scores.Count == 0) return choices;
        // Rotate within the admitted set when the explicit per-action cap
        // is smaller. Later visits must be able to reach every legal subset.
        var ranked = choices.OrderByDescending(c => scores.GetValueOrDefault(c.Cards)).ToArray();
        int take = Math.Min(options.ChoiceWidth, ranked.Length);
        if (take == ranked.Length) return ranked;
        int start = (int)((long)visit * take % ranked.Length);
        var result = new PlanCardChoice[take];
        for (int i = 0; i < take; i++) result[i] = ranked[(start + i) % ranked.Length];
        return result;
    }
}
