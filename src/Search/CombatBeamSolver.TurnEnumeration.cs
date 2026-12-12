using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models.Potions;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private readonly record struct TurnActionKey(
        PlanActionKind Kind, string Id, int OccurrenceOrSlot, int TargetIndex, uint? TargetId);

    private static bool TurnAdvanced(SearchNode parent, SearchNode child)
        => child.Snapshot.Turn > parent.Snapshot.Turn;

    // All returned children are owned by the caller, including witnesses from partial expansions.
    // Completeness is local to this exact prefix and the request's admissible resources.
    private List<SearchNode> BuildTurnChildren(SearchNode live, out bool complete)
    {
        var before = (_run.ChoiceReplayAttempts, _run.ChoiceReplayBudgetExhaustions, _run.ChoiceBranchesDroppedByBudget);
        List<SearchNode> children = BuildTrajectoryChildren(live, enumeratePhysicalCards: true);
        try
        {
            complete = before == (_run.ChoiceReplayAttempts, _run.ChoiceReplayBudgetExhaustions,
                    _run.ChoiceBranchesDroppedByBudget)
                && HasPhysicalTurnCoverage(live, children);
            return children;
        }
        catch
        {
            ReleaseDroppedSnapshots(children, []);
            throw;
        }
    }

    private bool HasPhysicalTurnCoverage(SearchNode parent, List<SearchNode> children)
    {
        var snapshot = parent.Snapshot;
        if (root.PlayerCount != 1 || root.CapturedRunModSubscriberCount != 0
            || root.CapturedCombatModSubscriberCount != 0 || root.CapturedBaseLibCardModifiers
            || parent.HasPredictionRisk || snapshot.HasRisk)
            return false;
        var simulator = (CombatPredictionSimulator)snapshot.Simulator;
        var combat = (SimulatedCombatState)simulator.State.CombatState;
        if (combat.HasPendingChoice) return false;

        var expected = new HashSet<TurnActionKey>();
        Dictionary<string, int> occurrences = new(StringComparer.Ordinal);
        foreach (var card in simulator.State.GetPlayerCombatState(_player).Hand.Cards)
        {
            string id = card.Preview.Id.Entry;
            int occurrence = occurrences.GetValueOrDefault(id);
            occurrences[id] = occurrence + 1;
            if (!combat.CanPlayCard(simulator, card)) continue;
            // Choice materialization has semantic and physical-occurrence quotas.
            // A returned best choice remains playable even if coverage cannot be certified.
            if (CardChoiceSupport.RequiresUnsupportedExistingChoice(card.Preview)
                || CardChoiceSupport.GetPotentialEffect(simulator, card) != null
                || !AddTurnTargets(expected, simulator, PlanActionKind.PlayCard, id, occurrence,
                    simulator.GetTargetType(card)))
                return false;
        }
        int slots = ((ICombatPredictionPlayerLimits)combat).GetPotionSlotCount(_player);
        if ((_earliestPotionTurn == null || snapshot.Turn >= _earliestPotionTurn)
            && (_maximumPotionUses == null || ExplicitPotionUseCount(parent) < _maximumPotionUses))
        {
            for (int slot = 0; slot < slots; slot++)
            {
                var potion = combat.GetPotionAtSlot(_player, slot);
                if (potion == null || !AllowsPotionUse(slot, potion.Id.Entry)) continue;
                // Only these directly resolved potion types have an audited choice-free action
                // space here. Other potions still use the shared simulation and produce witnesses.
                if (potion is not (FirePotion or BlockPotion or BloodPotion or EnergyPotion)
                    || !AddTurnTargets(expected, simulator, PlanActionKind.UsePotion, potion.Id.Entry,
                        slot, potion.TargetType))
                    return false;
            }
        }
        expected.Add(new(PlanActionKind.EndTurn, "", 0, -1, null));
        foreach (SearchNode child in children)
        {
            if (child.Action is not { } action || child.HasPredictionRisk || child.Snapshot.HasRisk
                || child.BoundaryReason != SearchBoundaryReason.None
                || action.Choice != null || action.NestedChoices is { Count: > 0 }
                || action.TurnStartChoices is { Count: > 0 })
                return false;
            if (action.Kind == PlanActionKind.EndTurn && !child.IsTerminal && !TurnAdvanced(parent, child))
                return false;
            bool potion = action.Kind == PlanActionKind.UsePotion;
            var key = new TurnActionKey(action.Kind, potion ? action.PotionId : action.CardId,
                potion ? action.PotionSlot : action.CardOccurrence, action.TargetIndex, action.TargetCombatId);
            if (!expected.Remove(key)) return false;
        }
        return expected.Count == 0;
    }

    private static bool AddTurnTargets(HashSet<TurnActionKey> expected, CombatPredictionSimulator simulator,
        PlanActionKind kind, string id, int occurrenceOrSlot, TargetType targetType)
    {
        if (targetType == TargetType.AnyEnemy)
        {
            var enemies = simulator.State.Enemies;
            for (int index = 0; index < enemies.Count; index++)
                if (simulator.State.IsHittable(enemies[index]))
                    expected.Add(new(kind, id, occurrenceOrSlot, index, enemies[index].CombatId));
            return true;
        }
        if (targetType is not (TargetType.None or TargetType.Self or TargetType.AllEnemies
                or TargetType.RandomEnemy or TargetType.TargetedNoCreature)
            && !(kind == PlanActionKind.UsePotion && targetType == TargetType.AnyPlayer))
            return false;
        expected.Add(new(kind, id, occurrenceOrSlot, -1, null));
        return true;
    }
}
