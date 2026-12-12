using CombatSolver.Engine.Common;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver;

internal sealed partial class TeamNativePotionBranch
{
    private IReadOnlyList<PlanCardChoice> BuildChoices(CardChoiceSpec spec, Random? sampling)
    {
        var choices = CardChoiceSupport.BuildChoices(spec, _names, _options.MaxPileChoices,
            _options.MaxHandChoices);
        int limit = spec.SourcePile == PileType.Hand ? _options.MaxHandChoices : _options.MaxPileChoices;
        int previousLimit = spec.SourcePile == PileType.Hand ? DefaultOptions.MaxHandChoices : DefaultOptions.MaxPileChoices;
        if (!spec.IsImplicitAllSelection && limit != previousLimit && choices.Count > limit)
        {
            // Existing defaults retain guaranteed physical copies for certain native selections.
            // An explicitly narrower or wider pool is an absolute local search cap.
            choices = choices.Take(limit).ToArray();
            Limits |= TeamBoundaryKind.ChoiceSamplingLimited;
        }
        if (!spec.IsImplicitAllSelection)
        {
            // Include physical occurrences. A bounded set may collapse equivalent copies,
            // so the conservative result can be partial even when their effects coincide.
            int min = Math.Min(spec.MinCount, spec.Options.Count);
            int max = Math.Min(spec.MaxCount, spec.Options.Count);
            long total = 0;
            for (int take = min; take <= max; take++)
            {
                int k = Math.Min(take, spec.Options.Count - take);
                long combinations = 1;
                for (int i = 1; i <= k && combinations <= choices.Count; i++)
                    combinations = combinations * (spec.Options.Count - i + 1) / i;
                total += combinations;
                if (total > choices.Count)
                {
                    Limits |= TeamBoundaryKind.ChoiceSamplingLimited;
                    break;
                }
            }
        }
        if (sampling == null || choices.Count <= _options.ChoiceWidth) return choices;
        // Sample physical selections independently at every decision. The full
        // ordered set is still enumerated when validating a route or an oracle.
        Limits |= TeamBoundaryKind.ChoiceSamplingLimited;
        var order = choices.ToArray();
        sampling.Shuffle(order);
        return order[.._options.ChoiceWidth];
    }

    // A received route may have been found with wider local candidate pools. Reconstruct
    // this group directly against the live legal options of the current frozen branch.
    private IReadOnlyList<PlanCardChoice> ChoicesFor(CardChoiceSpec spec, Random? sampling,
        IReadOnlyList<string>? wanted, int offset, int group, ulong? chooser)
    {
        if (wanted == null) return BuildChoices(spec, sampling);
        if (offset >= wanted.Count || spec.MaxCount < spec.MinCount) return [];
        string prefix = chooser.HasValue ? FormattableString.Invariant($"@{chooser}:") : string.Empty;
        var available = CardChoiceSupport.ToTokens(spec.Options, spec.Options, spec.SourceCards, _names.Card);
        if (spec.IsImplicitAllSelection)
        {
            var required = new PlanCardChoice(spec.Effect, spec.SourcePile, available, ContextId: spec.ContextId);
            var tokens = EncodeChoices(required, group, chooser);
            if (tokens.Length > wanted.Count - offset) return [];
            for (int i = 0; i < tokens.Length; i++)
                if (tokens[i] != wanted[offset + i]) return [];
            return [required];
        }

        int min = Math.Min(spec.MinCount, available.Count);
        int max = Math.Min(spec.MaxCount, available.Count);
        if (wanted[offset] == prefix + FormattableString.Invariant($"skip#{group}"))
            return min == 0 ? [new(spec.Effect, spec.SourcePile, [], ContextId: spec.ContextId)] : [];
        var byToken = new Dictionary<string, PlanCardToken>(StringComparer.Ordinal);
        foreach (var token in available)
            byToken.TryAdd(prefix + ChoiceToken(token, group), token);
        var selected = new List<PlanCardToken>();
        while (selected.Count < max && offset + selected.Count < wanted.Count &&
            byToken.Remove(wanted[offset + selected.Count], out var card))
            selected.Add(card);
        return selected.Count > 0 && selected.Count >= min
            ? [new(spec.Effect, spec.SourcePile, selected, ContextId: spec.ContextId)] : [];
    }
}
