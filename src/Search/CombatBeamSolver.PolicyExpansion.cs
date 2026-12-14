namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private PolicyExpansion? _choiceExpansion;

    // Owned by one auxiliary lane. Visits can only widen a sample. A fingerprint
    // is never used here to reuse a simulator, infer equivalence or prove a loss.
    private sealed class PolicyExpansion(bool widen)
    {
        private readonly List<PreparedCardAction> cards = new(12);
        private readonly List<PreparedPotionAction> potions = new(6);
        // Conserve ranks every legal sibling, including cheap alternatives
        // below the first visit's top-k. Only sampling lanes need a visit map.
        private Dictionary<StateFingerprint, byte>? visits = widen ? new() : null;
        private readonly record struct ChoiceKey(StateFingerprint Parent, StateFingerprint Pending,
            string Source, int Occurrence, int Target, PlanChoiceEffect Effect, string Context, bool Potion);
        private Dictionary<ChoiceKey, byte>? choiceVisits;
        private Dictionary<IReadOnlyList<PlanCardToken>, float>? routed;
        internal int RoutedScores { get; private set; }
        private int prefixes, offered, held, revisits;
        private int potionOffered, potionHeld, potionRevisits, potionRouted;
        internal CardChoiceSupport.ChoiceScorer? ChoiceScore { get; init; }
        private int parents, actions, deferred, widened, choices;
        private float[] inputs = [];
        private Candidate[] descriptors = [];
        internal bool Partial;
        internal static PolicyExpansion? For(IlsOptions options)
        {
            if (options.Role == IlsRole.Primary || !options.Enabled(IlsFeatures.Policy)) return null;
            bool sample = options.Enabled(IlsFeatures.Widen) && options.Role is IlsRole.Rescue or IlsRole.Explore;
            return new(sample)
            {
                ChoiceScore = sample && !CombatChoiceGuidance.DisableForEvaluation ? CombatChoiceGuidance.Bias : null
            };
        }

        internal void CompleteWidth() { visits = null; choiceVisits = null; }
        internal string Summary => $" prior_parents={parents} prior_actions={actions} prior_deferred={deferred}" +
            $" prior_widened={widened} prior_choices={choices} choice_prefixes={prefixes}" +
            $" choice_offered={offered} choice_deferred={held} choice_widened={revisits} choice_routed={RoutedScores}" +
            $" potion_choice_offered={potionOffered} potion_choice_deferred={potionHeld}" +
            $" potion_choice_widened={potionRevisits} potion_choice_routed={potionRouted}";

        internal bool SampleChoices(SearchNode parent, bool optional) => visits != null && optional
            && parent.Snapshot.ProjectedPlayerHp > 0 && parent.Snapshot.SandpitRemaining <= 0;

        internal IReadOnlyList<PlanCardChoice> SelectChoices(CombatBeamSolver solver, SearchNode parent,
            PlanAction action, SimulationSnapshot probe, CardChoiceSpec spec, SolverDisplayNames names,
            int pileLimit, int handLimit, bool potion = false)
        {
            if (CardChoiceSupport.ScoreFullRoute(spec) || potion && spec.Effect == PlanChoiceEffect.SetFreeThisCombat)
            {
                routed ??= new(ReferenceEqualityComparer.Instance);
                var all = CardChoiceSupport.BuildChoices(spec, names, pileLimit, handLimit,
                    new CardChoiceSupport.ChoiceWindow(probe.Simulator, solver._player, int.MaxValue,
                        ChoiceScore, routed), out _);
                if (potion) potionOffered += all.Count;
                return all;
            }
            // Even a single exhaustible card can be kept or removed.
            if (potion && spec is not { Effect: PlanChoiceEffect.Exhaust or PlanChoiceEffect.DiscardAndDraw,
                    MaxCount: > 0, IsImplicitAllSelection: false, PreserveOrderedRoutingResidues: false })
                return CardChoiceSupport.BuildChoices(spec, names, pileLimit, handLimit);
            var key = new ChoiceKey(parent.StateKey, probe.StateKey, potion ? action.PotionId : action.CardStateKey,
                potion ? action.PotionSlot : action.CardStateOccurrence, action.TargetIndex, spec.Effect, spec.ContextId, potion);
            choiceVisits ??= new();
            if (!choiceVisits.TryGetValue(key, out byte visit) && choiceVisits.Count >= 4096)
                return CardChoiceSupport.BuildChoices(spec, names, pileLimit, handLimit);
            int width = visit switch { 0 => 4, 1 => 8, 2 when !potion => 16, _ => int.MaxValue };
            if (potion) routed ??= new(ReferenceEqualityComparer.Instance);
            var result = CardChoiceSupport.BuildChoices(spec, names, pileLimit, handLimit,
                new CardChoiceSupport.ChoiceWindow(probe.Simulator, solver._player, width, ChoiceScore,
                    potion ? routed : null, PotionSubset: potion), out int count);
            if (potion)
            {
                potionOffered += count;
                potionHeld += count - result.Count;
                if (visit != 0) potionRevisits++;
            }
            if (count <= 4) return result;
            prefixes++;
            offered += count;
            held += count - result.Count;
            if (visit != 0) revisits++;
            if (count > result.Count)
            {
                Partial = true;
                choiceVisits[key] = (byte)(visit + 1);
            }
            return result;
        }
        private struct Candidate
        {
            internal float Score;
            internal bool Protected, Selected;
        }

        internal float Expand(CombatBeamSolver solver, SearchNode parent, ExpansionBatch batch, bool optional)
        {
            try
            {
                var plan = new ExpansionPlan(parent, CardNameFirst: true);
                foreach (var card in solver.EnumeratePlannedCardActions(plan)) cards.Add(card);
                if (optional || solver._potionStrategy.HasForcedDirectives)
                    foreach (var potion in solver.EnumeratePlannedPotionActions(plan))
                        if (optional || solver.IsRequiredPotion(parent, potion.Action)) potions.Add(potion);
                int count = cards.Count + potions.Count;
                // Lane-local buffers live only through this non-reentrant expansion.
                // Release all model handles in finally. Only value rows survive a visit.
                if (descriptors.Length < count) descriptors = new Candidate[Math.Max(16, count * 2)];
                var candidates = descriptors.AsSpan(0, count);
                Span<float> hidden = stackalloc float[CombatPolicyNetwork.Hidden];
                float endTurn = Rank(solver, parent, candidates, hidden, optional);
                bool limitedActions = Partial;
                // Execute selected descriptors in native order. This keeps tie-breaking
                // and the engine's per-action choice budgets independent of sort order.
                for (int i = 0; i < count; i++)
                {
                    // A sampled selector also sets Partial but must never
                    // suppress unrelated cards, potions or their targets.
                    if (limitedActions && !candidates[i].Selected) continue;
                    routed?.Clear();
                    bool card = i < cards.Count;
                    int first = card ? batch.Cards.Count : batch.Potions.Count;
                    if (card)
                        solver.GeneratePreparedCardAction(parent, cards[i], seed: null, replayForkGate: null,
                            batch: batch, allowPendingChoiceDeferral: false);
                    else if (solver.GeneratePreparedPotionAction(parent, potions[i - cards.Count], batch) != null)
                        throw new InvalidOperationException("串行先验展开意外返回了并行选择 frontier。");
                    int end = card ? batch.Cards.Count : batch.Potions.Count;
                    // Normalize the descriptor before looking at its outcomes. A
                    // choice only pays regret relative to this descriptor's best
                    // completion. Revealing more combinations cannot buy a bonus.
                    float prior = CombatPolicyGuidance.Bias(candidates[i].Score);
                    float bestChoice = float.NegativeInfinity;
                    for (int j = first; j < end; j++)
                    {
                        var node = card ? batch.Cards[j].Node : batch.Potions[j];
                        var move = node.Action!;
                        var choice = move.Choice ?? (move.NestedChoices is { Count: > 0 } nested ? nested[0] : null);
                        float score = candidates[i].Score;
                        // A legal zero-card answer competes with the other
                        // completions on equal terms, including its intact hand.
                        if (end - first > 1 && choice != null && !node.HasPredictionRisk)
                        {
                            score = ScoreChoice(solver, parent, i, hidden, choice, node);
                            choices++;
                        }
                        // A replay can copy the record with a new timing but retains
                        // the immutable token list. Scores live for this action only.
                        if (end - first > 1 && !node.HasPredictionRisk && choice != null &&
                            routed != null && routed.TryGetValue(choice.Cards, out float answer))
                        {
                            score += answer;
                            RoutedScores++;
                            if (!card) potionRouted++;
                        }
                        bestChoice = Math.Max(bestChoice, score);
                        node.Snapshot.ActionPrior = end - first == 1 ? prior : score;
                    }
                    if (end - first < 2) continue;
                    for (int j = first; j < end; j++)
                    {
                        var node = card ? batch.Cards[j].Node : batch.Potions[j];
                        node.Snapshot.ActionPrior = CombatPolicyGuidance.WithChoice(
                            prior, node.Snapshot.ActionPrior, bestChoice);
                    }
                }
                return endTurn;
            }
            finally
            {
                cards.Clear();
                potions.Clear();
                routed?.Clear();
            }
        }

        private float Rank(CombatBeamSolver solver, SearchNode parent, Span<Candidate> scores,
            Span<float> hidden, bool optional)
        {
            parents++;
            actions += scores.Length;
            // Score the pass in the same batch but keep it outside the selection quota.
            const int width = CombatPolicyFeatures.ActionWidth;
            int count = scores.Length + 1;
            int needed = checked(count * (width + 1));
            if (inputs.Length < needed) inputs = new float[Math.Max(16 * (width + 1), needed * 2)];
            var rows = inputs.AsSpan(0, count * width);
            var output = inputs.AsSpan(rows.Length, count);
            Span<float> state = stackalloc float[CombatPolicyFeatures.StateWidth];
            CombatPolicyFeatures.WriteState(parent.Snapshot.Simulator, solver._player, state);
            for (int i = 0; i < scores.Length; i++)
                scores[i] = new() { Protected = Write(solver, parent, i, rows.Slice(i * width, width), null, null) };
            CombatPolicyFeatures.WriteAction(parent.Snapshot.Simulator, solver._player,
                null, null, null, 0, 0, null, rows[^width..]);
            CombatPolicyNetwork.Evaluate(state, rows, output, hidden);
            int bestCard = -1;
            for (int i = 0; i < scores.Length; i++)
            {
                scores[i].Score = output[i];
                if (i < cards.Count && (bestCard < 0 || output[i] > output[bestCard])) bestCard = i;
            }
            Select(parent, scores, bestCard, optional);
            return CombatPolicyGuidance.Bias(output[^1]);
        }

        private void Select(SearchNode parent, Span<Candidate> scores, int bestCard, bool optional)
        {
            // The dedicated zero-potion probe and emergency positions stay exhaustive.
            bool allowWidening = scores.Length >= CombatPolicyGuidance.MinimumActions &&
                optional && parent.Snapshot.ProjectedPlayerHp > 0;
            if (!allowWidening || visits == null) return;
            if (bestCard >= 0) scores[bestCard].Protected = true;
            if (!visits.TryGetValue(parent.StateKey, out byte visit) && visits.Count >= 4096) return;
            visits[parent.StateKey] = (byte)Math.Min(4, visit + 1);
            int width = CombatPolicyGuidance.Width(visit, scores.Length);
            if (visit != 0) widened++;
            if (width >= scores.Length) return;
            // Stable top-k union mandatory moves. The unconditional EndTurn is
            // generated separately by the normal trajectory expansion.
            for (int pick = 0; pick < width; pick++)
            {
                int best = -1;
                for (int i = 0; i < scores.Length; i++)
                    if (!scores[i].Selected && (best < 0 || scores[i].Score > scores[best].Score)) best = i;
                scores[best].Selected = true;
            }
            foreach (ref var candidate in scores)
            {
                candidate.Selected |= candidate.Protected;
                if (candidate.Selected) continue;
                Partial = true;
                deferred++;
            }
        }

        private float ScoreChoice(CombatBeamSolver solver, SearchNode parent, int i, ReadOnlySpan<float> hidden,
            PlanCardChoice choice, SearchNode result)
        {
            Span<float> row = stackalloc float[CombatPolicyFeatures.ActionWidth];
            Write(solver, parent, i, row, choice, result);
            return CombatPolicyNetwork.Score(hidden, row);
        }

        private bool Write(CombatBeamSolver solver, SearchNode parent, int i, Span<float> x,
            PlanCardChoice? choice, SearchNode? result)
        {
            var sim = parent.Snapshot.Simulator;
            bool isCard = i < cards.Count;
            var card = isCard ? cards[i] : default;
            var potion = isCard ? default : potions[i - cards.Count];
            var move = isCard ? card.Action : potion.Action;
            var target = move.TargetIndex >= 0 ? sim.State.Enemies[move.TargetIndex] : null;
            var model = isCard ? sim.State.GetPlayerCombatState(solver._player).Hand.Cards[card.HandIndex].Preview : null;
            var after = result?.Snapshot.HasSimulator == true ? result.Snapshot.Simulator : null;
            CombatPolicyFeatures.WriteDescriptor(sim, solver._player, model, potion.Potion, target,
                card.EnergyCost, card.StarCost, choice, x, after, settled: after != null && choice != null);
            return choice == null && CombatPolicyGuidance.Protected(isCard ? card.CardType : null,
                isCard && card.RequiresUnsupportedExistingChoice,
                !isCard && solver._potionStrategy.HasForcedDirectives && solver.IsRequiredPotion(parent, move),
                parent.Snapshot.ProjectedPlayerHp < parent.Snapshot.PlayerHp, x);
        }
    }
}
