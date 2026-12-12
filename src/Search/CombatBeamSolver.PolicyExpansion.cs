using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // Owned by one auxiliary lane. Visits can only widen a sample. A fingerprint
    // is never used here to reuse a simulator, infer equivalence or prove a loss.
    private sealed class PolicyExpansion(bool widen)
    {
        private readonly List<PreparedCardAction> cards = new(12);
        private readonly List<PreparedPotionAction> potions = new(6);
        // Conserve ranks every legal sibling, including cheap alternatives
        // below the first visit's top-k. Only sampling lanes need a visit map.
        private Dictionary<StateFingerprint, byte>? visits = widen ? new() : null;
        private int parents, actions, deferred, widened, choices;
        internal bool Partial;
        internal static PolicyExpansion? For(IlsOptions options)
        {
            if (options.Role == IlsRole.Primary || !options.Enabled(IlsFeatures.Policy)) return null;
            return new(options.Enabled(IlsFeatures.Widen) && options.Role is IlsRole.Rescue or IlsRole.Explore);
        }

        internal void CompleteWidth() => visits = null;
        internal string Summary => $" prior_parents={parents} prior_actions={actions} prior_deferred={deferred}" +
            $" prior_widened={widened} prior_choices={choices}";
        private struct Candidate
        {
            internal float Score;
            internal bool Protected, Selected;
        }

        internal void Expand(CombatBeamSolver solver, SearchNode parent, ExpansionBatch batch, bool optional)
        {
            try
            {
                var plan = new ExpansionPlan(parent, CardNameFirst: true);
                foreach (var card in solver.EnumeratePlannedCardActions(plan)) cards.Add(card);
                if (optional || solver._potionStrategy.HasForcedDirectives)
                    foreach (var potion in solver.EnumeratePlannedPotionActions(plan))
                        if (optional || solver.IsRequiredPotion(parent, potion.Action)) potions.Add(potion);
                int count = cards.Count + potions.Count;
                if (count == 0) return;
                Span<Candidate> candidates = count <= 128 ? stackalloc Candidate[count] : new Candidate[count];
                Span<float> hidden = stackalloc float[CombatPolicyNetwork.Hidden];
                bool prepared = false;
                if (count >= CombatPolicyGuidance.MinimumActions)
                {
                    Prepare(solver, parent, hidden);
                    prepared = true;
                    Rank(solver, parent, candidates, hidden, optional);
                }
                // Execute selected descriptors in native order. This keeps tie-breaking
                // and the engine's per-action choice budgets independent of sort order.
                for (int i = 0; i < count; i++)
                {
                    if (Partial && !candidates[i].Selected) continue;
                    bool card = i < cards.Count;
                    int first = card ? batch.Cards.Count : batch.Potions.Count;
                    if (card)
                        solver.GeneratePreparedCardAction(parent, cards[i], seed: null, replayForkGate: null,
                            batch: batch, allowPendingChoiceDeferral: false);
                    else if (solver.GeneratePreparedPotionAction(parent, potions[i - cards.Count], batch) != null)
                        throw new InvalidOperationException("串行先验展开意外返回了并行选择 frontier。");
                    int end = card ? batch.Cards.Count : batch.Potions.Count;
                    for (int j = first; j < end; j++)
                    {
                        var node = card ? batch.Cards[j].Node : batch.Potions[j];
                        var move = node.Action!;
                        var choice = move.Choice ?? (move.NestedChoices is { Count: > 0 } nested ? nested[0] : null);
                        float score = count >= CombatPolicyGuidance.MinimumActions ? candidates[i].Score : 0;
                        if (choice is { Cards.Count: > 0 } && !node.HasPredictionRisk)
                        {
                            if (!prepared)
                            {
                                Prepare(solver, parent, hidden);
                                prepared = true;
                            }
                            score = Score(solver, parent, i, hidden, choice, node, out _);
                            choices++;
                        }
                        node.Snapshot.ActionPrior = CombatPolicyGuidance.Bias(score);
                    }
                }
            }
            finally
            {
                cards.Clear();
                potions.Clear();
            }
        }

        private static void Prepare(CombatBeamSolver solver, SearchNode parent, Span<float> hidden)
        {
            Span<float> state = stackalloc float[CombatPolicyFeatures.StateWidth];
            CombatPolicyFeatures.WriteState(parent.Snapshot.Simulator, solver._player, state);
            CombatPolicyNetwork.Prepare(state, hidden);
        }

        private void Rank(CombatBeamSolver solver, SearchNode parent, Span<Candidate> scores,
            ReadOnlySpan<float> hidden, bool optional)
        {
            parents++;
            actions += scores.Length;
            int bestCard = -1;
            for (int i = 0; i < scores.Length; i++)
            {
                float score = Score(solver, parent, i, hidden, null, null, out bool protect);
                scores[i] = new() { Score = score, Protected = protect };
                if (i < cards.Count && (bestCard < 0 || score > scores[bestCard].Score)) bestCard = i;
            }
            // The dedicated zero-potion probe and emergency positions stay exhaustive.
            if (visits == null || !optional || parent.Snapshot.ProjectedPlayerHp <= 0) return;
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

        private float Score(CombatBeamSolver solver, SearchNode parent, int i, ReadOnlySpan<float> hidden,
            PlanCardChoice? choice, SearchNode? result, out bool protect)
        {
            var sim = parent.Snapshot.Simulator;
            bool isCard = i < cards.Count;
            var card = isCard ? cards[i] : default;
            var potion = isCard ? default : potions[i - cards.Count];
            var move = isCard ? card.Action : potion.Action;
            var target = move.TargetIndex >= 0 ? sim.State.Enemies[move.TargetIndex] : null;
            var model = isCard ? sim.State.GetPlayerCombatState(solver._player).Hand.Cards[card.HandIndex].Preview : null;
            Span<float> x = stackalloc float[CombatPolicyFeatures.ActionWidth];
            CombatPolicyFeatures.WriteAction(sim, solver._player, model, potion.Potion, target,
                card.EnergyCost, card.StarCost, choice, x, Revealed(solver, result, choice));
            protect = CombatPolicyGuidance.Protected(isCard ? card.CardType : null,
                isCard && card.RequiresUnsupportedExistingChoice,
                !isCard && solver._potionStrategy.HasForcedDirectives && solver.IsRequiredPotion(parent, move),
                parent.Snapshot.ProjectedPlayerHp < parent.Snapshot.PlayerHp, x);
            return CombatPolicyNetwork.Score(hidden, x);
        }

        // A reveal is scored only after the normal simulator has made the choice.
        // The initial action prior never sees the result of a random generation.
        private static CardModel? Revealed(CombatBeamSolver solver, SearchNode? result, PlanCardChoice? choice)
        {
            if (choice?.Cards is not { Count: 1 } || result?.Snapshot.HasSimulator != true) return null;
            var state = result.Snapshot.Simulator.State.GetPlayerCombatState(solver._player);
            var token = choice.Cards[0];
            if (choice.Effect == PlanChoiceEffect.MoveToDrawTop && state.DrawPile.TopCard is { } top && Matches(top.Preview))
                return top.Preview;
            if (choice.Effect == PlanChoiceEffect.GenerateToHand)
                for (int i = state.Hand.Cards.Count - 1; i >= 0; i--)
                    if (Matches(state.Hand.Cards[i].Preview)) return state.Hand.Cards[i].Preview;
            return null;

            bool Matches(CardModel value) => value.Id.Entry == token.CardId && value.CurrentUpgradeLevel == token.UpgradeLevel;
        }
    }
}
