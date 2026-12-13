using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // A setup receipt is local to a frozen Start root. No simulator or model
    // survives enumeration. Keep the ordered prompt tokens as well as the Play stamp.
    internal sealed record SetupReceipt(IReadOnlyList<PlanCardChoice> Choices, ContinuationStamp Play);
    internal SetupReceipt? RequiredSetup { private get; init; }
    private SetupReceipt? _focusedSetup;
    private SimulationSnapshot.Frozen? _focusedCheckpoint;

    internal SetupReceipt[] SettledOpenings()
    {
        if (!_includeTurnSetup || root.PlayerCount != 1 || root.PlayerPhase != PlayerTurnPhase.Start)
            return [];
        using var isolation = SimulationNotificationIsolation.Enter();
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = BuildTurnSetupRoots();
        try
        {
            return candidates.Where(c => c.Choices.Count > 0 && !c.Snapshot.HasRisk &&
                    !c.Snapshot.PlayerDead && !c.Snapshot.AllEnemiesDead)
                .Select(c => new SetupReceipt(c.Choices, Stamp(c.Snapshot))).ToArray();
        }
        finally
        {
            foreach (var c in candidates) c.Snapshot.ReleaseSimulator();
        }
    }

    private ContinuationStamp Stamp(SimulationSnapshot snapshot) =>
        ContinuationStamp.CapturePredicted(_player, snapshot.Simulator, _startTurnNumber, _forecast, _startTurnNumber);

    private IReadOnlyList<(IReadOnlyList<PlanCardChoice> Choices, SimulationSnapshot Snapshot)> SearchOpenings()
    {
        bool guide = RequiredSetup == null && VerificationRoute == null && _fixedPrefixActions.Count == 0 &&
            policy.Ils is { Role: not IlsRole.Primary } && !policy.VerifyIncrementalSearch &&
            policy.Diagnostics.PathObserver == null && (policy.LocalLane != null || policy.Ils.TacticalPreference != null);
        var priors = guide ? new OpeningPriors() : null;
        var roots = BuildTurnSetupRoots(priors);
        if (RequiredSetup is { } required)
        {
            int found = -1;
            for (int i = 0; i < roots.Count; ++i)
            {
                var candidate = roots[i];
                if (found < 0 && SameObservedChoices(candidate.Choices, required.Choices) &&
                    Stamp(candidate.Snapshot) == required.Play) found = i;
                else candidate.Snapshot.ReleaseSimulator();
            }
            if (found < 0) throw new InvalidDataException("Setup receipt no longer matches a legal Play root.");
            _focusedSetup = required;
            if (VerificationRoute == null) _focusedCheckpoint = new(roots[found].Snapshot);
            return [roots[found]];
        }
        if (roots.Count == 0 || priors == null) return roots;
        var options = policy.Ils!;

        // Keep the fair, exhaustive rotation on lane zero. Each specialist owns
        // a single independent tree, including transpositions and restart receipts.
        int selected = -1;
        double best = double.NegativeInfinity;
        // Rotate the stable tie-breaker only. Equal hands should not force
        // all specialists to explore the very first physical choice.
        int offset = ((int)options.Role - 1) % roots.Count;
        for (int n = 0; n < roots.Count; ++n)
        {
            int i = (n + offset) % roots.Count;
            var snapshot = roots[i].Snapshot;
            if (snapshot.HasRisk || snapshot.PlayerDead || snapshot.AllEnemiesDead) continue;
            double score = OpeningHandUtility(snapshot.Simulator.State.GetPlayerCombatState(_player), options,
                Math.Max(0, snapshot.PlayerHp - snapshot.ProjectedPlayerHp))
                + priors.Bonus(roots[i].Choices, options);
            if (score > best) (best, selected) = (score, i);
        }
        if (selected < 0) return roots;
        var focus = roots[selected];
        _focusedSetup = new(focus.Choices, Stamp(focus.Snapshot));
        _focusedCheckpoint = new(focus.Snapshot);
        for (int i = 0; i < roots.Count; ++i)
            if (i != selected) roots[i].Snapshot.ReleaseSimulator();
        policy.Diagnostics.Info($"[CombatSolver/Test] SETUP_FOCUS role={options.Role} tactic={options.TacticalPreference} root={selected + 1}/{roots.Count}");
        return [focus];
    }

    // Score the revealed options before the fork. A choice is an answer, not
    // an instruction to play the card, so there is no speculative target.
    internal static void WriteSetupPrior(CombatPredictionSimulator sim, Player actor, CardModel card, Span<float> action)
    {
        var pc = sim.State.GetPlayerCombatState(actor);
        int energy = card.EnergyCost.CostsX ? pc.Energy : Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.Local));
        int stars = card.HasStarCostX ? pc.Stars : Math.Max(0, card.CurrentStarCost);
        CombatPolicyFeatures.WriteAction(sim, actor, card, null, null, energy, stars, null, action);
    }

    // Routing copies the choice record, but preserves the exact immutable token
    // list. Do not collapse distinct physical answers having the same card id.
    internal sealed class OpeningPriors
    {
        private readonly Dictionary<IReadOnlyList<PlanCardToken>, (float Choice, float Policy)> _scores =
            new(ReferenceEqualityComparer.Instance);

        internal void Observe(CombatPredictionSimulator sim, Player player, TurnStartChoiceRequest request,
            IReadOnlyList<PlanCardChoice> choices)
        {
            if (choices.Count < 2 || request.Spec is not { } spec || CombatChoiceGuidance.DisableForEvaluation) return;
            Span<float> scores = choices.Count <= 128 ? stackalloc float[choices.Count] : new float[choices.Count];
            CombatChoiceGuidance.ScorePrompt(sim, player, spec, choices, scores, request, raw: true);
            Span<float> state = stackalloc float[CombatPolicyNetwork.StateWidth];
            Span<float> hidden = stackalloc float[CombatPolicyNetwork.Hidden];
            Span<float> row = stackalloc float[CombatPolicyNetwork.ActionWidth];
            if (spec.Effect == PlanChoiceEffect.GenerateToHand)
            {
                CombatPolicyFeatures.WriteState(sim, player, state);
                CombatPolicyNetwork.Prepare(state, hidden);
            }
            for (int i = 0; i < choices.Count; ++i)
            {
                var cards = choices[i].Cards;
                float prior = 0;
                if (spec.Effect == PlanChoiceEffect.GenerateToHand && cards.Count == 1)
                {
                    var card = spec.Options.Where(c => CardChoiceSupport.MatchesToken(c, cards[0]))
                        .ElementAt(cards[0].OptionOccurrence);
                    WriteSetupPrior(sim, player, card.Preview, row);
                    prior = CombatPolicyNetwork.Score(hidden, row);
                }
                if (cards.Count > 0) _scores[cards] = (scores[i], prior);
            }
        }

        internal (float Choice, float Policy) Read(PlanCardChoice choice) => _scores.GetValueOrDefault(choice.Cards);

        internal double Bonus(IReadOnlyList<PlanCardChoice> path, IlsOptions options)
        {
            // A bounded tiebreaker for draw / power specialists. The additional
            // worker can favor the learned ordering without changing Lane 0.
            if (path.Count == 0) return 0;
            var (choice, policy) = Read(path[0]);
            double score = .7 * choice / (1 + Math.Abs(choice)) + .15 * CombatPolicyGuidance.Bias(policy);
            return score * (options.TacticalPreference == OpeningFamily.Cycle ? 2 :
                options.Role == IlsRole.Explore ? 3 : .45);
        }
    }

    internal static double OpeningHandUtility(SimPlayerCombatState player, IlsOptions options, int incoming)
    {
        var hand = player.Hand.Cards;
        double utility = 0;
        foreach (var entry in hand)
        {
            var card = entry.Preview;
            if (!CombatValueFeatures.Affordable(player, card, false) || card.LocalKeywords.Contains(CardKeyword.Unplayable)) continue;
            int cost = card.EnergyCost.CostsX ? player.Energy :
                Math.Max(0, card.EnergyCost.GetWithModifiers(CostModifiers.Local));
            int draw = CombatValueFeatures.Draw(card, hand.Count);
            int growth = card.Type == CardType.Power ? 1 : 0;
            int attack = CombatValueFeatures.Strike(card, player) * CombatValueFeatures.Hits(card, player.Energy, player.Stars);
            int defense = CombatValueFeatures.Amount(card, "Block");
            int energy = CombatValueFeatures.Amount(card, "Energy");
            double raw = (options.TacticalPreference, options.Role) switch
            {
                (OpeningFamily.Cycle, _) => draw + growth + energy + (cost == 0 ? 1 : 0),
                (OpeningFamily.Tempo, _) => attack + defense + energy,
                (_, IlsRole.Rescue) => draw + energy,
                (_, IlsRole.Conserve) => growth,
                _ => attack + Math.Min(defense, incoming)
            };
            utility += raw / Math.Max(1, cost);
        }
        return utility;
    }
}
