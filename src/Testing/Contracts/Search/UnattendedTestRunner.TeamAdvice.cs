using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private sealed partial class ScenarioBuilder
    {
        public async Task<ScenarioContext> BuildTeamAdviceAsync(CharacterModel character, EncounterModel encounter, bool recordReplay = false)
        {
            bool guard = runner._request.ScenarioId == "TEAM-ADVICE-GUARD";
            int count = runner._request.ScenarioId.StartsWith("TEAM-ROUND-MATRIX-", StringComparison.Ordinal)
                ? int.Parse(runner._request.ScenarioId["TEAM-ROUND-MATRIX-".Length..], System.Globalization.CultureInfo.InvariantCulture) : 2;
            if (runner._request.ScenarioId.StartsWith("TEAM-POTION-JOINT-ROUND-CHOICES-", StringComparison.Ordinal) &&
                int.TryParse(runner._request.ScenarioId.Split('-')[^1], out int requestedSeats)) count = requestedSeats;
            bool forms = runner._request.ScenarioId == "TEAM-POTION-JOINT-FORMS";
            if (forms || runner._request.ScenarioId is "TEAM-POTION-JOINT-DOWNED-COMPOST" or "TEAM-POTION-JOINT-STEAM"
                or "TEAM-POTION-JOINT-SANDPIT" or "TEAM-POTION-JOINT-ILLUSION"
                or "TEAM-POTION-JOINT-PAUSE-START" or "TEAM-POTION-JOINT-PAUSE-END") count = 3;
            bool proofFour = runner._request.ScenarioId is "TEAM-POTION-JOINT-WORKER-PROOF-4" or "TEAM-POTION-JOINT-EXACT-4";
            if (proofFour) count = 4;
            if (runner._request.ScenarioId is not (SoloOpeningChoicesScenario or SoloPillageScenario) && count is < 2 or > 4)
                throw new ArgumentOutOfRangeException(nameof(count));
            Player[] members = Enumerable.Range(1, count)
                .Select(id => Player.CreateForNewRun(character, UnlockState.all, (ulong)id)).ToArray();
            bool queen = runner._request.ScenarioId == "TEAM-POTION-JOINT-QUEEN-DOMINION";
            var run = RunState.CreateForNewRun(members, ActModel.GetDefaultList().Select(a => a.ToMutable()).ToArray(),
                [], queen ? GameMode.Dread : GameMode.Standard, false, queen || forms ? 10 : 0, runner._request.Seed);
            RunManager.Instance.SetUpNewSingleplayer(run, shouldSave: false);
            if (recordReplay) RunManager.Instance.CombatReplayWriter.IsEnabled = true;
            await PreloadManager.LoadRunAssets(members.Select(p => p.Character));
            await PreloadManager.LoadActAssets(run.Acts[0]);
            await RunManager.Instance.FinalizeStartingRelics();
            RunManager.Instance.Launch();
            if (runner._host != null) runner._host.RootSceneContainer.SetCurrentScene(NRun.Create(run));
            await RunManager.Instance.SetActInternal(forms ? 2 : 0);
            RunManager.Instance.RunLocationTargetedBuffer.OnLocationChanged(run.RunLocation);
            RunManager.Instance.MapSelectionSynchronizer.OnLocationChanged(run.MapLocation);
            foreach (Player player in members)
            {
                ClearRunDeck(run, player);
                await InjectRunCardAsync(run, player, new UnattendedCardInjection
                    { CardId = !proofFour && !guard && player == members[0] ? "BASH" : "STRIKE_IRONCLAD",
                      EnchantmentId = proofFour ? "SHARP" : null, EnchantmentAmount = proofFour ? 90 : 1 });
                if (proofFour) await InjectRunCardAsync(run, player, new UnattendedCardInjection { CardId = "BURN" });
            }
            if (runner._request.ScenarioId == "TEAM-POTION-JOINT-WORKER-DIRECTIVES")
                foreach (var player in members) InjectPotionForTest(player, "BLOCK_POTION");
            if (proofFour) InjectPotionForTest(members[1], "BLOCK_POTION");
            if (guard) InjectPotionForTest(members[0], "BLOCK_POTION");
            MapPointType mapPoint = encounter.RoomType switch
            {
                RoomType.Elite => MapPointType.Elite,
                RoomType.Boss => MapPointType.Boss,
                _ => MapPointType.Monster,
            };
            if (queen) run.SetDominion(ModelDb.GetById<MegaCrit.Sts2.Core.Models.Dread.DominionModel>(
                ModelDb.GetId(typeof(MegaCrit.Sts2.Core.Models.Dread.Dominions.QueenDominion))));
            await RunManager.Instance.EnterRoomDebug(encounter.RoomType, mapPoint, encounter.ToMutable(), showTransition: false);
            while (CombatManager.Instance.DebugOnlyGetState() is not {} state ||
                state.Players.Any(p => p.PlayerCombatState?.Phase != PlayerTurnPhase.Play))
            {
                runner.EnsureWithinDeadline();
                await runner.NextFrameAsync();
            }
            CombatState = CombatManager.Instance.DebugOnlyGetState()!;
            StartedTurn = 1;
            return new(character, encounter, CombatState, LocalContext.GetMe(CombatState)!, 1, [], [], []);
        }
    }

    private async Task<bool> AssertTeamAdviceAsync(CombatState state)
    {
        bool guard = _request.ScenarioId == "TEAM-ADVICE-GUARD";
        var enemy = state.Enemies.Single();
        if (guard) state.Players[1].Creature.SetCurrentHpInternal(1);
        else enemy.SetCurrentHpInternal(17);
        var root = TeamDecisionRoot.Capture(state);
        TeamSearchResult full = await Task.Run(() => TeamAdviceSearch.SearchAdaptive(root, 10000, TimeSpan.FromSeconds(2), default, null, seed: 11));
        AssertTeamReplay(root, full);
        TeamSearchResult plan = guard ? TeamOpeningOracle(root) : full;
        if (plan.Boundary != null || plan.Won == guard || plan.Members.Any(m => m.HpAfter <= 0) ||
            TeamDecisionRoot.Capture(state).Fingerprint != root.Fingerprint)
            throw new InvalidOperationException($"Team advice fixture: {plan.Boundary}; won={plan.Won}.");
        if (guard)
        {
            if (plan.Actions.Single(a => a.Kind == "Potion") is not {} bottle || bottle.ActorId != 1 ||
                bottle.TargetId != state.Players[1].Creature.CombatId || plan.Members[0].PotionsUsed.Length != 1)
                throw new InvalidOperationException("Shield was not assigned to the threatened teammate.");
        }
        else if (!plan.Actions.Select(a => a.ItemId).SequenceEqual(["BASH", "STRIKE_IRONCLAD"]))
            throw new InvalidOperationException("Native joint lethal requires Bash before teammate Strike.");
        foreach (var step in plan.Actions)
        {
            var actor = state.Players.Single(p => p.NetId == step.ActorId);
            var target = state.PlayerCreatures.Concat(state.Enemies).FirstOrDefault(c => c.CombatId == step.TargetId);
            if (step.Kind == "Card")
            {
                var card = actor.PlayerCombatState!.Hand.Cards.First(c => c.Id.Entry == step.ItemId);
                var action = new PlayCardAction(card, target);
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(action);
                await action.CompletionTask;
            }
            else if (step.Kind == "Potion")
            {
                var potion = actor.PotionSlots.Single(p => p?.Id.Entry == step.ItemId)!;
                potion.EnqueueManualUse(target);
                while (actor.PotionSlots.Contains(potion) || target!.Block == 0)
                {
                    EnsureWithinDeadline();
                    await NextFrameAsync();
                }
            }
            else
            {
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(actor, 1));
            }
        }
        if (guard)
            while (state.Players.Any(p => p.PlayerCombatState is not { TurnNumber: 2, Phase: PlayerTurnPhase.Play }))
            {
                EnsureWithinDeadline();
                await NextFrameAsync();
            }
        if (enemy.IsDead != plan.Won || plan.Members.Any(m => state.Players.Single(p => p.NetId == m.PlayerId).Creature.CurrentHp != m.HpAfter))
            throw new InvalidOperationException("Native enemy or player HP differs from joint advice.");
        _completedChecks.Add($"TeamAdvice:NativeTwoPlayers:won={plan.Won}:transitions={plan.Transitions}:hp={string.Join(',', plan.Members.Select(m => m.HpAfter))}:loss={string.Join(',', plan.Members.Select(m => m.HpLost))}:potions={string.Join(',', plan.Members.Select(m => m.PotionsUsed.Length))}");
        return plan.Won;
    }
}
