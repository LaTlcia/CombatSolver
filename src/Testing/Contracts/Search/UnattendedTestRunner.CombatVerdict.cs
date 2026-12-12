using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    // Called only by the native-fixture host holding an isolated run.
    internal static Player SubmitUniqueNativeDefeat(CombatState combat, SolverResult result)
    {
        var player = combat.Players.Single();
        if (!result.ExhaustiveNoVictory || player.PotionSlots.Any(p => p != null)
            || player.PlayerCombatState!.Hand.Cards.Any(c => c.CanPlay()))
            throw new InvalidOperationException($"Expected a certified defeat with only EndTurn available. " +
                $"game={typeof(CombatState).Module.ModuleVersionId} host={ExactEndgameHost.IsReviewed(combat, player.PlayerCombatState!.AllCards)} " +
                $"capabilities={PredictionRitsuCapabilityAudit.CaptureHealingRejection(exactEndgame: true)} " +
                $"healing={PredictionRitsuHealingAudit.CaptureHealingRejection(exactEndgame: true)} " +
                $"health={PredictionHealthCallbackAudit.Capture(combat, exactEndgame: true)} " +
                $"cards={PredictionCardCallbackAudit.Capture(player.PlayerCombatState.AllCards, exactEndgame: true)}");
        CombatManager.Instance.OnEndedTurnLocally();
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(
            new EndPlayerTurnAction(player, player.PlayerCombatState.TurnNumber));
        return player;
    }

    internal static async Task AssertNativeFixedVictory(CombatState combat, SolverResult result)
    {
        var player = combat.Players.Single();
        foreach (var action in result.BestNode.Actions)
        {
            if (action.Kind != PlanActionKind.PlayCard) throw new InvalidOperationException("Expected a fixed attack.");
            var card = SolverController.FindCardForDeployment(player.PlayerCombatState!.Hand.Cards.ToList(), action);
            if (!card.TryManualPlay(combat.GetCreature(action.TargetCombatId)))
                throw new InvalidOperationException("Native target or card rejected.");
            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
        }
        if (!player.Creature.IsAlive || combat.Enemies.Any(e => e.IsAlive))
            throw new InvalidOperationException("Native allocation did not win.");
    }
}
