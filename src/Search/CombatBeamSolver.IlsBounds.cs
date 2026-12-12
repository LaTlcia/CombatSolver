using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // Size limits control the optional proof workload. Reaching a limit yields Unknown.
    private HashSet<CardModel>? _ilsProofRootCards;

    private bool CanCertifyIlsRoot(SearchNode seed)
    {
        bool eligible = root.PlayerCount == 1 && !_includeTurnSetup && seed.Parent == null
            && seed.ActionCount == 0 && root.CapturedCardCount is > 0 and <= 4
            && root.Enemies.Count == 1 && !seed.Snapshot.HasRisk
            && root.CapturedRunModSubscriberCount == 0 && root.CapturedCombatModSubscriberCount == 0
            && !root.CapturedBaseLibCardModifiers && root.SearchablePotionCount == 0
            && _potionPolicy == SolverPotionPolicy.Smart && _minimumPotionUses == 0
            && !_potionStrategy.HasForcedDirectives && !_theftPolicy.HasValue
            && !policy.EffectiveHasGrowthTargets && policy.EffectiveGrowthBudgets == default
            && policy.RelicTargets.Count == 0 && seed.Snapshot.HasSimulator
            && HasNoIlsProofPotions((SimulatedCombatState)seed.Snapshot.Simulator.State.CombatState);
        if (eligible)
        {
            _ilsProofRootCards = new(ReferenceEqualityComparer.Instance);
            foreach (var card in seed.Snapshot.Simulator.State.GetPlayerCombatState(_player).AllCards)
                _ilsProofRootCards.Add(card.Original);
        }
        return eligible;
    }

    private bool HasNoIlsProofPotions(SimulatedCombatState combat)
    {
        int slots = ((ICombatPredictionPlayerLimits)combat).GetPotionSlotCount(_player);
        for (int slot = 0; slot < slots; slot++)
            if (combat.GetPotionAtSlot(_player, slot) != null) return false;
        return true;
    }

    // Validate coverage against raw playable physical card occurrences and target IDs.
    // A missing sibling, duplicated equivalent hand-removal representatives, options,
    // unsupported target forms or a truncated choice replay leave the prefix unproved.
    private bool IsCompleteIlsExpansion(SearchNode parent, List<SearchNode> children)
    {
        if (!parent.Snapshot.HasSimulator || parent.HasPredictionRisk
            || _run.ChoiceReplayAttempts != 0 || _run.ChoiceReplayBudgetExhaustions != 0
            || _run.ChoiceBranchesDroppedByBudget != 0)
            return false;
        var sim = (CombatPredictionSimulator)parent.Snapshot.Simulator;
        var combat = (SimulatedCombatState)sim.State.CombatState;
        if (!HasNoIlsProofPotions(combat)) return false;

        var playerState = sim.State.GetPlayerCombatState(_player);
        if (_ilsProofRootCards == null || playerState.AllCards.Any(c => !_ilsProofRootCards.Contains(c.Original)))
            return false;
        var expected = new HashSet<(string Card, int Occurrence, uint? Target)>();
        Dictionary<string, int> counts = new(StringComparer.Ordinal);
        foreach (var card in playerState.Hand.Cards)
        {
            string id = card.Preview.Id.Entry;
            int occurrence = counts.GetValueOrDefault(id);
            counts[id] = occurrence + 1;
            if (!combat.CanPlayCard(sim, card)) continue;
            switch (sim.GetTargetType(card))
            {
                case TargetType.AnyEnemy:
                    foreach (var enemy in sim.State.Enemies)
                        if (sim.State.IsHittable(enemy))
                            expected.Add((id, occurrence, enemy.CombatId));
                    break;
                case TargetType.None:
                case TargetType.Self:
                case TargetType.AllEnemies:
                case TargetType.RandomEnemy:
                case TargetType.TargetedNoCreature:
                    expected.Add((id, occurrence, null));
                    break;
                default:
                    return false;
            }
        }

        bool endTurn = false;
        foreach (SearchNode child in children)
        {
            PlanAction? action = child.Action;
            if (child.HasPredictionRisk || child.Snapshot.HasRisk
                || child.BoundaryReason != SearchBoundaryReason.None || action == null
                || action.Choice != null || action.NestedChoices is { Count: > 0 }
                || action.TurnStartChoices is { Count: > 0 })
                return false;
            if (action.Kind == PlanActionKind.EndTurn && !endTurn) endTurn = true;
            else if (action.Kind != PlanActionKind.PlayCard
                || !expected.Remove((action.CardId, action.CardOccurrence, action.TargetCombatId)))
                return false;
        }
        return endTurn && expected.Count == 0;
    }

    private int? IlsStrategicFloor(SearchNode child)
    {
        if (child.IsTerminal || !CanUseRetainedPrimaryHpBound(root, policy)
            || !child.Snapshot.HasSimulator || child.HasPredictionRisk || child.Snapshot.HasRisk
            || child.BoundaryReason != SearchBoundaryReason.None
            || child.Snapshot.OutstandingStolenResource != 0 || child.Snapshot.StrategicHpCredit != 0)
            return null;
        int recovery = StrategicHpRecoveryBound.ComponentHealingUpperBound(
            child.Snapshot.Simulator, _player,
            root.PostCombatRelicHeal.UnconditionalHeal + root.PostCombatRelicHeal.WoundedHeal,
            includePotionHealing: true, maximumExplicitPotionUses: _maximumPotionUses,
            potionStrategy: _potionStrategy, effectivePotionPolicy: _potionPolicy, useReviewedSources: true);
        return recovery == int.MaxValue ? null
            : StrategicHpLowerBound(child.Snapshot, _strategicBossHpRelief, recovery);
    }

    // Both proofs walk the exact prefix tree. The loss/turn proof is independent
    // of healing: RecordDamageReceived only adds positive unblocked damage and
    // player turns never run backwards. Strategic ordering also values healing.
    private bool TryCertifyIlsLossTurn(SearchNode seed, SearchNode witness, IlsPrefixTree tree,
        Func<SearchNode, List<SearchNode>?> expand, out int loss, out int turn, out List<SearchNode> winners)
        => ProveIlsFrontier(seed, witness, tree, expand, lossTurnOnly: true, out loss, out turn, out winners);

    private bool TryCertifyIlsVictory(SearchNode seed, SearchNode witness, IlsPrefixTree tree,
        Func<SearchNode, List<SearchNode>?> expand, out int? lossFloor)
    {
        bool proved = ProveIlsFrontier(seed, witness, tree, expand, lossTurnOnly: false,
            out int minimum, out _, out _);
        lossFloor = proved ? minimum : null;
        return proved;
    }

    private bool ProveIlsFrontier(SearchNode seed, SearchNode witness, IlsPrefixTree tree,
        Func<SearchNode, List<SearchNode>?> expand, bool lossTurnOnly,
        out int loss, out int turn, out List<SearchNode> winners)
    {
        loss = witness.Snapshot.CumulativePlayerHpLost;
        turn = witness.Snapshot.CombatEndedTurn ?? witness.Turn;
        winners = [witness];
        if (!IsEligibleWitness(witness)) return false;
        double witnessCost = TrajectoryCost(witness);
        bool mayExpand = lossTurnOnly || CanUseRetainedPrimaryHpBound(root, policy);
        var open = new Queue<SearchNode>();
        open.Enqueue(seed);
        int visited = 0, extraExpansions = 0;
        while (open.TryDequeue(out SearchNode? node))
        {
            if (++visited > 160 || node.HasPredictionRisk || node.Snapshot.HasRisk
                || node.BoundaryReason != SearchBoundaryReason.None)
                return false;
            int incurred = node.Snapshot.CumulativePlayerHpLost;
            if (node.IsTerminal)
            {
                if (IsSimulatedVictory(node))
                {
                    int killTurn = node.Snapshot.CombatEndedTurn ?? node.Turn;
                    if (incurred < loss || incurred == loss && killTurn < turn)
                    {
                        (loss, turn) = (incurred, killTurn);
                        winners.Clear();
                    }
                    if (incurred == loss && killTurn == turn && !ReferenceEquals(witness, node))
                        winners.Add(node);
                    if (IsEligibleWitness(node)) witnessCost = Math.Min(witnessCost, TrajectoryCost(node));
                }
                else if (!node.Snapshot.PlayerDead) return false;
                continue;
            }
            if (lossTurnOnly)
            {
                // At the same loss AND turn a different action can still win on that
                // turn; collect every tied winner for the final policy's tiebreak.
                if (incurred > loss || incurred == loss && node.Turn > turn) continue;
            }
            else if (tree.GetStrategicFloor(node) is { } floor && floor > witnessCost && incurred >= loss)
            {
                // Strict strategic disadvantage. A healing/growth/turn tie cannot
                // be discarded, even when no smaller raw loss is possible.
                continue;
            }
            if (!tree.TryGetChildren(node, out var children))
            {
                if (!mayExpand || ++extraExpansions > 24 || expand(node) == null
                    || !tree.TryGetChildren(node, out children))
                    return false;
            }
            if (!tree.HasCompleteExpansion(node)) return false;
            foreach (SearchNode child in children) open.Enqueue(child);
        }
        return true;

        static bool IsEligibleWitness(SearchNode node)
            => IsSimulatedVictory(node) && node.PotionCount == 0 && node.Snapshot.ProjectedDeathSaveUseCount == 0
                && node.Snapshot.OutstandingStolenResource == 0 && !node.Snapshot.ForfeitsEncounterGold;
    }
}
