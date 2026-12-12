using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task CheckTeamCard(ScenarioContext scenario, string id)
    {
        var registered = ModelDb.AllCards.Where(c => c.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly
            && c.GetType().Assembly == typeof(CardModel).Assembly).ToArray();
        if (id == "CATALOG")
        {
            _completedChecks.Add("TeamCards:" + string.Join(",", registered.Select(c => c.Id.Entry).Order()));
            return;
        }
        await CheckOneTeamCard(scenario.CombatState, id);
        if (id == "CACOPHONY")
        {
            var effect = scenario.CombatState.Players[0].Creature.Powers
                .OfType<MegaCrit.Sts2.Core.Models.Powers.CacophonyPower>().Single();
            effect.DynamicVars.Cards.BaseValue = 1;
            await CheckOneTeamCard(scenario.CombatState, "POMMEL_STRIKE");
            _completedChecks.Add("TeamCard:CACOPHONY:crossedDrawThreshold");
        }
    }

    private async Task CheckOneTeamCard(CombatState state, string id)
    {
        if (!SaveManager.Instance.SeenFtue("shuffle_ftue")) SaveManager.Instance.MarkFtueAsComplete("shuffle_ftue");
        var actor = state.Players[0];
        var target = state.Players[1];
        var foe = state.Enemies.Single();
        actor.PlayerCombatState!.GainEnergy(12);
        actor.PlayerCombatState.GainStars(3);
        await InjectCardAsync(state,actor,new() {CardId=id,Pile="Hand"});
        var card = actor.PlayerCombatState!.Hand.Cards.Last(c => c.Id.Entry == id);
        var root = TeamNativePotionBranch.Capture(state);
        var found = root.Successors(default).First(a => a.Action.Kind=="Card" && a.Action.ItemId==id &&
            (card.TargetType is not (TargetType.AnyPlayer or TargetType.AnyAlly) || a.Action.TargetId==target.Creature.CombatId));
        var sim = found.Branch.Simulator;
        var expected = state.Players.Select(p => CaptureSimulated(sim,(SimulatedCombatState)sim.State.CombatState,p,foe,false)).ToArray();
        var recipient = card.TargetType == TargetType.Self ? null : state.Creatures.FirstOrDefault(c => c.CombatId == found.Action.TargetId);
        var selector = new PlannedCardSelector(found.Branch.LastPotionChoices);
        using var own = RunManager.Instance.CardSelectorStack.PushSelector(actor,selector);
        using var ally = RunManager.Instance.CardSelectorStack.PushSelector(target,selector);
        var action = new PlayCardAction(card,recipient);
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(action);
        while (!action.CompletionTask.IsCompleted) { EnsureWithinDeadline(); await NextFrameAsync(); }
        await action.CompletionTask;
        if (action.Exception != null) throw new InvalidOperationException("Native card failed",action.Exception);
        for(int i=0;i<state.Players.Count;i++)
            AssertSnapshotEqual(expected[i],CaptureActual(state,state.Players[i],foe,false),"TeamCard",id);
        _completedChecks.Add("TeamCard:"+id+":bothSeats");
    }
}
