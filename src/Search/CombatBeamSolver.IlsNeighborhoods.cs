using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // The hint only ranks freshly simulated legal successors. Mutable card state,
    // target and choices always come from the current position.
    private static bool SameIlsDescriptor(PlanAction actual, PlanAction hint)
        => actual.Turn == hint.Turn
            && actual.Kind == hint.Kind && actual.CardId == hint.CardId
            && actual.CardStateKey == hint.CardStateKey
            && actual.CardStateOccurrence == hint.CardStateOccurrence
            && actual.TargetIndex == hint.TargetIndex && actual.TargetCombatId == hint.TargetCombatId
            && actual.PotionSlot == hint.PotionSlot && actual.PotionId == hint.PotionId;

    private static bool SameIlsMove(PlanAction? actual, PlanAction? hint)
        => actual != null && hint != null && SameIlsDescriptor(actual, hint)
            && actual.NestedChoicesBeforePrimary == hint.NestedChoicesBeforePrimary
            && SameObservedChoice(actual.Choice, hint.Choice)
            && SameObservedChoices(actual.NestedChoices, hint.NestedChoices)
            && SameObservedChoices(actual.TurnStartChoices, hint.TurnStartChoices);

    private static int ChooseIlsCut(IReadOnlyList<SearchNode> path, Random random, int attempt, IlsRole role)
    {
        if (attempt % 5 == 2 && CombatValueGuidance.Enabled(role) && path.Count is > 2 and <= 256)
        {
            Span<double> values = stackalloc double[path.Count];
            CombatValueGuidance.RankSolo(path, values, role);
            int worst = -1;
            for (int i = 1; i < path.Count - 1; i++)
                if (CombatValueGuidance.HasSoloValue(path[i]) && (worst < 0 || values[i] < values[worst])) worst = i;
            if (worst > 0) return worst - 1;
        }
        return AdaptiveIlsSchedule.ChooseCut(path, random, attempt,
            static node => node.Snapshot.CumulativePlayerHpLost, static node => node.Turn);
    }

    // Replay one omission at a time in a private branch. In particular, do not call the normal
    // Children callback: it publishes every terminal sibling before any resource comparison.
    private SearchNode? TryConserveSmartPotion(SearchNode win, Func<bool> stop, ref int trials)
    {
        if (!EligibleLossWin(win)) return null;
        var suffix = new Stack<PlanAction>();
        SearchNode? reference = null;
        try
        {
            for (SearchNode? cursor = win; cursor?.Parent is { } parent && cursor.Action is { } action; cursor = parent)
            {
                if (stop() || trials == 0) break;
                if (action.Kind == PlanActionKind.UsePotion &&
                    _potionStrategy.Resolve(action.PotionSlot, action.PotionId) == SolverPotionDirective.Smart)
                {
                    trials--;
                    SearchNode? candidate = ReplayOmission(parent, suffix, stop, action.PotionSlot, out var bottle);
                    if (candidate != null)
                    {
                        bool accepted = false;
                        try
                        {
                            if (!stop() && EligibleLossWin(candidate) && candidate.PotionCount == win.PotionCount - 1 &&
                                candidate.Snapshot.CumulativePlayerHpLost <= win.Snapshot.CumulativePlayerHpLost)
                            {
                                reference ??= RefreshReleasedFallback(win);
                                accepted = !stop() && PotionConservation.EquivalentExceptBottle(reference.Snapshot.Simulator,
                                    candidate.Snapshot.Simulator, _player.NetId, action.PotionSlot, bottle);
                            }
                            if (accepted && !stop()) return candidate;
                            accepted = false;
                        }
                        finally { if (!accepted) candidate.Snapshot.ReleaseSimulator(); }
                    }
                }
                suffix.Push(action);
            }
            return null;
        }
        finally { if (reference != null && !ReferenceEquals(reference, win)) reference.Snapshot.ReleaseSimulator(); }
    }

    private SearchNode? ReplayOmission(SearchNode prefix, IEnumerable<PlanAction> suffix, Func<bool> stop, int slot,
        out PotionModel? bottle)
    {
        var branch = RefreshReleasedFallback(prefix);
        bottle = ((SimulatedCombatState)branch.Snapshot.Simulator.State.CombatState).GetPotionAtSlot(_player, slot);
        bool owned = !ReferenceEquals(branch, prefix);
        try
        {
            if (branch.StateKey != prefix.StateKey)
                throw new InvalidOperationException("省药复核的前缀回放改变了状态。");
            foreach (var action in suffix)
            {
                if (stop() || branch.IsTerminal) return null;
                var chosen = ReplayOmissionStep(branch, action);
                if (chosen == null) return null;
                if (owned) branch.Snapshot.ReleaseSimulator();
                branch = chosen;
                owned = true;
            }
            if (!owned || !branch.IsTerminal) return null;
            owned = false;
            return branch;
        }
        finally { if (owned) branch.Snapshot.ReleaseSimulator(); }
    }

    private SearchNode? ReplayOmissionStep(SearchNode parent, PlanAction action)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (parent.IsTerminal || parent.HasPredictionRisk || parent.BoundaryReason != SearchBoundaryReason.None
            || action.Turn != parent.Turn || !parent.Snapshot.Simulator.IsInProgress
            || action.NestedChoicesBeforePrimary < 0
            || action.NestedChoicesBeforePrimary > (action.NestedChoices?.Count ?? 0)) return null;

        // Resolve one physical action using the same legality and potion-policy gates as expansion.
        // A changed hand may move the card's ID occurrence, but never its state occurrence.
        var plan = new ExpansionPlan(parent, CardNameFirst: true);
        PlanAction? current = null;
        switch (action.Kind)
        {
            case PlanActionKind.PlayCard:
                foreach (var card in EnumeratePlannedCardActions(plan, enumeratePhysicalCards: true, requested: action))
                {
                    if (card.RequiresUnsupportedExistingChoice && action.Choice == null) return null;
                    current = card.Action;
                    break;
                }
                break;
            case PlanActionKind.UsePotion:
                foreach (var potion in EnumeratePlannedPotionActions(plan, action))
                {
                    if (PotionChoiceSupport.RequiresChoice(potion.Potion) != (action.Choice != null)) return null;
                    current = potion.Action;
                    break;
                }
                break;
            case PlanActionKind.EndTurn:
                if (action.Choice != null || action.NestedChoices is { Count: > 0 }) return null;
                current = new PlanAction(PlanActionKind.EndTurn, parent.Turn);
                break;
        }
        if (current == null || current.CardUpgradeLevel != action.CardUpgradeLevel
            || current.CardEnchantmentId != action.CardEnchantmentId || current.ReplayCount != action.ReplayCount)
            return null;
        current = current with
        {
            Choice = action.Choice,
            NestedChoices = action.NestedChoices,
            NestedChoicesBeforePrimary = action.NestedChoicesBeforePrimary,
            TurnStartChoices = action.TurnStartChoices,
        };
        if (!SameIlsMove(current, action)) return null;

        var snapshot = ReplayPlannedChoiceBranch(parent, current, validateSelections: true);
        if (snapshot == null) return null;
        bool transferred = false;
        try
        {
            if (snapshot.BoundaryReason != SearchBoundaryReason.None || snapshot.HasRisk || snapshot.PlayerDead
                || !GrowthCostPolicy.AllowsBrightestFlame(policy.BrightestFlameMaxHpLossLimit,
                    root.InitialBrightestFlameMaxHpSpent, snapshot.BrightestFlameMaxHpSpent)
                || action.Kind != PlanActionKind.EndTurn && action.EndsPlayerTurn != (snapshot.Turn > parent.Turn))
                return null;
            if (action.TurnStartChoices is { Count: > 0 } choices)
            {
                if (action.Kind != PlanActionKind.EndTurn && !action.EndsPlayerTurn) return null;
                foreach (var choice in choices)
                    if (choice is { Effect: PlanChoiceEffect.ApplyKnowledgeCurse, Timing: PlanChoiceTiming.EnemyTurn }
                        && !KnowledgeDemonChoiceSupport.Consumed(
                            (SimulatedCombatState)parent.Snapshot.Simulator.State.CombatState,
                            (SimulatedCombatState)snapshot.Simulator.State.CombatState, choice))
                        return null;
            }
            var child = action.Kind switch
            {
                PlanActionKind.PlayCard => CreatePlannedCardChild(parent, current, snapshot),
                PlanActionKind.UsePotion => CreatePlannedPotionChild(parent, current, snapshot),
                _ => CreatePlannedEndTurnChild(parent, current, snapshot),
            };
            if (child.IsTerminal || child.Turn > parent.Turn)
                child = child with { Outcome = CreateUncomparedTurnOutcome(child) };
            transferred = true;
            return child;
        }
        finally { if (!transferred) snapshot.ReleaseSimulator(); }
    }

    private static readonly Lazy<HashSet<string>> PowerCardIds = new(() => ModelDb.AllCards
        .Where(card => card.Type == CardType.Power).Select(card => card.Id.Entry).ToHashSet(StringComparer.Ordinal));

    // An idle one-turn buff postpones the same hit that EndTurn already paid.
    // Keep it legal for explicit policy, perturbation and later combinations.
    private bool IsIdleTurnPotion(SearchNode parent, SearchNode child)
    {
        var before = parent.Snapshot;
        var after = child.Snapshot;
        if (after.ExpiringAttributes <= before.ExpiringAttributes &&
            (!after.SingleTurnMultiplier || before.SingleTurnMultiplier)) return false;
        if (_potionPolicy != SolverPotionPolicy.Smart || _minimumPotionUses > 0
            || child.Action is not { Kind: PlanActionKind.UsePotion } move
            || _potionStrategy.Resolve(move.PotionSlot, move.PotionId) != SolverPotionDirective.Smart
            || !before.HasSimulator || !after.HasSimulator || after.PotionEnablesFollowUp || after.TurnPowerValue > before.TurnPowerValue
            || after.StrategicEffects != before.StrategicEffects || after.FutureResourceValue != before.FutureResourceValue
            || after.PlayerHp != before.PlayerHp || after.PlayerMaxHp != before.PlayerMaxHp
            || after.ProjectedPlayerHp != before.ProjectedPlayerHp || after.PlayerBlock != before.PlayerBlock
            || after.EnemyHp != before.EnemyHp || after.EnemyBlock != before.EnemyBlock
            || after.EnemyWeakTurns != before.EnemyWeakTurns || after.EnemyVulnerableTurns != before.EnemyVulnerableTurns
            || after.OstyHp != before.OstyHp || after.DamageWindow.Pending != before.DamageWindow.Pending)
            return false;
        return true;
    }

    private static double IlsRepairScore(SearchNode parent, SearchNode child, int style, bool valueLongSetup)
    {
        SimulationSnapshot before = parent.Snapshot;
        SimulationSnapshot after = child.Snapshot;
        // All terms are marginal, and the block term is capped by the next projected loss.
        int covered = Math.Min(Math.Max(0, after.PlayerBlock - before.PlayerBlock),
            Math.Max(0, before.PlayerHp - before.ProjectedPlayerHp));
        // Temporary bonuses are payable only until the next boundary. A hit
        // or block consumes some of that opportunity and records the actual
        // result directly. Do not charge its disappearance as lost growth.
        int turnGain = after.TurnPowerValue - before.TurnPowerValue;
        double result = IlsDamageWindow.Gain(before, after) * (style == 1 ? 2.0 : 1.0)
            + (after.EnemyVulnerableTurns - before.EnemyVulnerableTurns) * 6.0
            + covered * (style == 0 ? 2.0 : 1.0)
            - (after.CumulativePlayerHpLost - before.CumulativePlayerHpLost) * 3.0
            - (child.PotionStrategicCost - parent.PotionStrategicCost)
            + Math.Min(0, after.TacticalChoicePrior)
            + Math.Max(0, turnGain)
            + (IlsDamageWindow.SetupValue(after) - IlsDamageWindow.SetupValue(before) - turnGain
                + after.LatentSetupValue - before.LatentSetupValue) * (style == 2 ? 2.0 : 0.3);
        // End-turn resolution can unlock energy, draw and enemy intents. Score its
        // realized effects but do not treat next turn's new hand as a free setup gain.
        if (child.Turn == parent.Turn)
            result += (after.FutureResourceValue - before.FutureResourceValue) * (style == 2 ? 1.0 : 0.15);
        if (valueLongSetup && style == 2 && child.Turn == parent.Turn && child.Action is { } move)
        {
            // Guide one repair style toward payoffs beyond this turn. Only full
            // simulated victories determine the final route.
            if (move.Kind == PlanActionKind.PlayCard && PowerCardIds.Value.Contains(move.CardId))
                result += 7 * Math.Clamp(before.EnemyHp / 25.0, 1, 6);
            result += Math.Max(0, after.TacticalChoicePrior);
            result += Math.Max(0, after.OstyHp - before.OstyHp) * 1.5;
            int extraCards = Math.Max(0, after.HandCount - before.HandCount
                + (move.Kind == PlanActionKind.PlayCard ? 1 : 0));
            result += extraCards * Math.Min(4, after.Energy) * 2;
            if (move.Kind == PlanActionKind.UsePotion)
                result -= (child.PotionStrategicCost - parent.PotionStrategicCost) * 0.5;
            if (before.FocusTargetCombatId is { } focus && move.TargetCombatId == focus) result += 4;
        }
        return result;
    }

    // Keep variation *within* a descriptor without buying it more lottery
    // tickets. For n independent uniforms with maximum m, m^n is uniform.
    // Shift the group to that ceiling; its internal ordering stays intact.
    private static void RankExploration(List<SearchNode> children, Random random, Span<double> scores)
    {
        for (int start = 0; start < children.Count;)
        {
            int end = start;
            double max = 0;
            do
            {
                double u = random.NextDouble();
                max = Math.Max(max, u);
                scores[end++] = u;
            } while (end < children.Count && SameIlsDescriptor(children[start].Action!, children[end].Action!));
            int count = end - start;
            double shift = count == 1 ? 0 : Math.Pow(max, count) - max;
            for (; start < end; start++) scores[start] = 6d * (scores[start] + shift - .5);
        }
    }

    // At a potion/pass decision the pass has already paid this attack in
    // CumulativePlayerHpLost. Charging the next intent only on that edge
    // makes spending a bottle look like protection against two enemy turns.
    private static int IlsResidualThreat(SearchNode parent, SearchNode child, bool potionWindow)
        => potionWindow && child.Turn != parent.Turn ? 0
            : Math.Max(0, child.Snapshot.PlayerHp - child.Snapshot.ProjectedPlayerHp);

    private static SearchNode ChooseIlsChild(List<SearchNode> children, SearchNode parent,
        Random random, int style, bool perturb, PlanAction? oldMove, PlanAction? hint, bool valueLongSetup, SearchNode? preferred = null,
        IlsRole role = IlsRole.Primary, bool resourceWalk = false)
    {
        // One randomly chosen alternative at the cut; then a deterministic repair.
        if (perturb && SampleIlsAlternative(children, oldMove, random) is { } alternative) return alternative;
        SearchNode? lethal = null;
        foreach (var candidate in children)
            if (IsSimulatedVictory(candidate) && (lethal == null || candidate.PotionStrategicCost < lethal.PotionStrategicCost))
                lethal = candidate;
        if (lethal != null) return lethal;
        if (hint != null && children.Find(n => SameIlsMove(n.Action, hint)) is { } replay)
            return replay;
        if (children.Count == 1) return children[0];
        bool potionWindow = role == IlsRole.Rescue &&
            !children.Exists(c => c.Action?.Kind == PlanActionKind.PlayCard);
        using var pressure = children.Count >= 16 ? PressureBatch.Rent(children.Count) : null;
        if (pressure != null)
        {
            foreach (var child in children)
            {
                var s = child.Snapshot;
                // Projected HP already includes block, pets and direct-death mechanics.
                // Stress the residual threat without giving block credit a second time.
                pressure.Add(s.PlayerHp, 0, IlsResidualThreat(parent, child, potionWindow), IlsDamageWindow.Gain(parent.Snapshot, s));
            }
            CandidatePressure.Evaluate(pressure);
        }
        bool explore = role == IlsRole.Explore && !resourceWalk;
        int guided = explore || CombatValueGuidance.Enabled(role) ? children.Count : 0;
        Span<double> prior = guided <= 128 ? stackalloc double[guided] : new double[guided];
        if (explore) RankExploration(children, random, prior);
        else if (guided > 0) CombatValueGuidance.RankSolo(children, prior, role);
        int bestIndex = 0;
        (bool Safe, bool Useful, double Score, bool Preferred, double Tail) best = default;
        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            int incoming = IlsResidualThreat(parent, child, potionWindow);
            double bias = role switch
            {
                IlsRole.Rescue => -2d * incoming,
                IlsRole.Conserve => -2d * (child.PotionStrategicCost - parent.PotionStrategicCost),
                _ => 0
            };
            var rank = (!(child.Snapshot.PlayerDead || child.HasPredictionRisk), !child.Snapshot.IdleTurnPotion,
                IlsRepairScore(parent, child, style, valueLongSetup) + bias + child.Snapshot.ActionPrior + (guided > 0 ? prior[i] : 0) + (pressure?.Scores[i] ??
                    CandidatePressure.Scalar(Math.Clamp(child.Snapshot.PlayerHp, 0, 2048), 0,
                        Math.Min(incoming, 2048),
                        IlsDamageWindow.Gain(parent.Snapshot, child.Snapshot))),
                ReferenceEquals(child, preferred), child.Score);
            if (i == 0 || rank.CompareTo(best) > 0) { best = rank; bestIndex = i; }
        }
        return children[bestIndex];
    }
}
