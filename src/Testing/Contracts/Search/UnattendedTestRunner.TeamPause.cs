using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamPauseAsync(CombatState state)
    {
        var mode = _request.ScenarioId["TEAM-POTION-JOINT-PAUSE-".Length..].Split('-')[0];
        bool action = mode == "ACTION", ending = mode == "END";
        if (mode is not ("ACTION" or "START" or "END") || state.Players.Count < (action ? 2 : 3))
            throw new InvalidOperationException($"Unsupported team pause fixture {mode}/{state.Players.Count}.");
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!saves.SeenFtue("shuffle_ftue")) saves.MarkFtueAsComplete("shuffle_ftue");
        var actor = state.Players[0];
        var enemy = state.Enemies.Single();
        enemy.SetCurrentHpInternal(Math.Max(enemy.CurrentHp, 80));
        foreach (var player in state.Players)
        {
            await ClearPlayerPilesAsync(player);
            if (action) continue;
            await OrbCmd.AddSlots(player, 2);
            await InjectOrbAsync(player, new() { OrbId = "LIGHTNING_ORB" });
            await InjectOrbAsync(player, new() { OrbId = "PLASMA_ORB" });
            foreach (var id in new[] { "STRIKE_IRONCLAD", "DEFEND_IRONCLAD", "BASH", "ANGER", "HEADBUTT", "DEFEND_DEFECT", "STRIKE_SILENT" })
                await InjectCardAsync(state, player, new() { CardId = id, Pile = "Discard" });
            if (player == actor) continue;
            await InjectPowerAsync(state, player, new() { Target = "Player", PowerId = ending ? "STAMPEDE_POWER" : "STRATAGEM_POWER" });
            if (ending) await InjectCardAsync(state, player, new() { CardId = "HEADBUTT", Pile = "Hand" });
            else
            {
                await InjectCardAsync(state, player, new() { CardId = "DEFEND_SILENT", Pile = "Draw", Count = 2 });
                if (player == state.Players[1])
                    await InjectPowerAsync(state, player, new() { Target = "Player", PowerId = "TYRANNY_POWER" });
                // One seat finishes while a sibling is waiting, the other resumes
                // inside AfterPlayerTurnStart. Both must dispatch Rupture once.
                await InjectPowerAsync(state, player, new() { Target = "Player", PowerId = "RUPTURE_POWER", Amount = 2 });
                await InjectPowerAsync(state, player, new() { Target = "Player", PowerId = "CRIMSON_MANTLE_POWER",
                    Amount = 7, DynamicVars = new() { ["SelfDamage"] = 1 } });
            }
        }
        if (action)
        {
            foreach (string id in new[] { "CASCADE", "STRIKE_SILENT", "DEFEND_SILENT", "STRIKE_IRONCLAD", "DEFEND_IRONCLAD" })
                await InjectCardAsync(state, actor, new() { CardId = id, Pile = "Hand" });
            foreach (string id in new[] { "PREPARED", "ACROBATICS", "PREPARED", "STRIKE_DEFECT", "DEFEND_DEFECT",
                         "STRIKE_REGENT", "DEFEND_REGENT", "DEADLY_POISON", "BACKFLIP" })
                await InjectCardAsync(state, actor, new() { CardId = id, Pile = "Draw" });
            SetEnergy(actor, 3);
        }

        var root = TeamDecisionRoot.Capture(state);
        var stats = new TeamActionCache(0) { PauseLog = [] };
        var branch = root.NativeRoot?.ForSearch(new(), stats) ?? throw new InvalidOperationException(root.Boundary);
        MoveStateSnapshot[] Snapshots(TeamNativePotionBranch node)
            => state.Players.Select(p => CaptureSimulated(node.Simulator,
                (SimulatedCombatState)node.Simulator.State.CombatState, p, enemy, false)).ToArray();
        PredictionRngState[] LiveStreams()
        {
            var rng = state.RunState.Rng;
            return [rng.Shuffle.CaptureState(), rng.CombatCardGeneration.CaptureState(), rng.CombatPotionGeneration.CaptureState(),
                rng.CombatCardSelection.CaptureState(), rng.CombatEnergyCosts.CaptureState(), rng.CombatTargets.CaptureState(),
                rng.CombatOrbGeneration.CaptureState(), rng.MonsterAi.CaptureState(), rng.Niche.CaptureState(),
                ..state.Players.Select(p => p.PlayerRng.NonCombatGeneration.CaptureState())];
        }
        var parent = Snapshots(branch);
        var rngBefore = LiveStreams();
        IEnumerable<(TeamAction? Card, string[]? Tokens, TeamNativePotionBranch Branch)> Candidates()
        {
            if (action)
            {
                foreach (var edge in branch.Successors(default, actorFilter: actor.NetId))
                    if (edge.Action.ItemId == "CASCADE") yield return (edge.Action, edge.Action.Choices, edge.Branch);
            }
            else foreach (var edge in branch.EndRoundSuccessors(default)) yield return (null, edge.Choices, edge.Branch);
        }
        using var paths = Candidates().GetEnumerator();
        if (!paths.MoveNext()) throw new InvalidOperationException($"Team pause {mode}: {branch.RoundBoundaryReason}.");
        var selected = paths.Current;
        var predicted = Snapshots(selected.Branch);
        if (mode == "START")
        {
            var shadow = (SimulatedCombatState)selected.Branch.Simulator.State.CombatState;
            foreach (var seat in state.Players.Skip(1))
                if (shadow.GetAmount<StrengthPower>(seat.Creature) != seat.Creature.GetPowerAmount<StrengthPower>() + 2)
                    throw new InvalidOperationException("Resumed start did not apply Rupture exactly once.");
            selected.Branch.Simulator.AssertForkable();
        }
        var rngAfter = selected.Branch.RngPosition();
        var plans = action ? selected.Branch.LastPotionChoices : selected.Branch.LastRoundChoices;
        string[] expected = action ? ["PREPARED", "ACROBATICS", "PREPARED"] :
            ending ? ["STAMPEDE_POWER", "STAMPEDE_POWER"] : ["STRATAGEM_POWER", "STRATAGEM_POWER", "TYRANNY_POWER"];
        if (!plans.Select(choice => choice.SourceId).SequenceEqual(expected))
            throw new InvalidOperationException($"Team pause {mode} sources: {string.Join("/", plans.Select(c => c.SourceId))}.");
        if (!paths.MoveNext() || paths.Current.Tokens!.SequenceEqual(selected.Tokens!) ||
            stats.Starts != 1 || stats.Resumes != plans.Count + 1 ||
            !stats.PauseLog.Select(p => p.Prefix).Distinct().SequenceEqual(Enumerable.Range(0, plans.Count)) ||
            stats.PauseLog.Any(p => p.NextListener == null || p.Waiting.Length == 0 || p.Streams.Length != 9 + state.Players.Count))
            throw new InvalidOperationException($"Team pause {mode} prefix did not fork: starts={stats.Starts}, " +
                $"resumes={stats.Resumes}, pauses={string.Join(',', stats.PauseLog.Select(p => $"{p.Source}/{p.Prefix}/{p.NextListener}"))}.");
        var parentAfter = Snapshots(branch);
        var siblingAfter = Snapshots(selected.Branch);
        var replay = action ? root.NativeRoot!.Successors(default, selected.Card).Single().Branch
            : root.NativeRoot!.EndRoundSuccessors(default, selected.Tokens).Single().Branch;
        var replayed = Snapshots(replay);
        for (int index = 0; index < parent.Length; index++)
        {
            AssertSnapshotEqual(parent[index], parentAfter[index], "TeamPauseRoot", mode);
            AssertSnapshotEqual(predicted[index], siblingAfter[index], "TeamPauseSibling", mode);
            AssertSnapshotEqual(predicted[index], replayed[index], "TeamPauseReplay", mode);
        }
        if (!LiveStreams().SequenceEqual(rngBefore) || !branch.RngPosition().SequenceEqual(rngBefore) ||
            !selected.Branch.RngPosition().SequenceEqual(rngAfter) || !replay.RngPosition().SequenceEqual(rngAfter))
            throw new InvalidOperationException("Team pause mutated parent or sibling RNG.");
        foreach (var started in selected.Branch.Simulator.History.OfType<CombatPredictionCardPlayStartedEntry>())
            if (!selected.Branch.Simulator.History.OfType<CombatPredictionCardPlayFinishedEntry>()
                .Any(end => ReferenceEquals(end.CardPlay, started.CardPlay)))
                throw new InvalidOperationException("Team pause lost paired CardPlay identity.");
        // Dispose the enumeration's notification isolation before advancing native actions.
        paths.Dispose();
        var selector = new PlannedCardSelector(plans);
        var manager = RunManager.Instance;
        if (action)
        {
            using var scope = manager.CardSelectorStack.PushSelector(actor, selector);
            var native = new PlayCardAction(actor.PlayerCombatState!.Hand.Cards.Single(card => card.Id.Entry == "CASCADE"), null);
            manager.ActionQueueSynchronizer.RequestEnqueue(native);
            while (!native.CompletionTask.IsCompleted) { EnsureWithinDeadline(); await NextFrameAsync(); }
            await native.CompletionTask;
            if (native.Exception != null) throw new InvalidOperationException("Native nested Cascade failed.", native.Exception);
        }
        else
        {
            var order = plans.Select(choice => state.Players.Single(p => p.NetId == choice.Chooser)).ToArray();
            if (stats.PauseLog[0].Waiting.Length != 2 ||
                !stats.PauseLog[0].Waiting.SequenceEqual(state.Players.Skip(1).Select(p => p.NetId)))
                throw new InvalidOperationException("Native pause lost the waiting seats.");
            int current = 0;
            async Task<IReadOnlyList<CardModel>> Answer(Player seat)
            {
                if (!ending)
                    while (actor.PlayerCombatState!.Phase != PlayerTurnPhase.Play)
                    { EnsureWithinDeadline(); await NextFrameAsync(); }
                var point = stats.PauseLog.Single(p => p.Prefix == current && p.Chooser == seat.NetId);
                if (!LiveStreams().SequenceEqual(point.Streams))
                    throw new InvalidOperationException($"Native RNG mismatch before {mode}/{current}.");
                var choice = plans[current++];
                return (await selector.GetSelectedCards(choice.SourcePile.GetPile(seat).Cards, 1, 1)).ToArray();
            }
            if (ending) await FinishWithRemoteEndChoicesAsync(state, order, Answer);
            else await FinishWithRemoteTeamChoicesAsync(state, order, null, Answer);
        }
        selector.AssertConsumed();
        for (int index = 0; index < predicted.Length; index++)
            AssertSnapshotEqual(predicted[index], CaptureActual(state, state.Players[index], enemy, false),
                "TeamPauseNative", $"{mode}/P{index + 1}");
        if (!LiveStreams().SequenceEqual(rngAfter)) throw new InvalidOperationException($"Final RNG mismatch for {mode}.");
        _completedChecks.Add($"TeamPause:{mode}:starts={stats.Starts}:resumes={stats.Resumes}:layers={plans.Count}:" +
            $"allSeats={state.Players.Count}:streams={rngAfter.Length}:parentSiblingReplayNative");
    }

    private async Task FinishWithRemoteEndChoicesAsync(CombatState state, Player[] order,
        Func<Player, Task<IReadOnlyList<CardModel>>> answer)
    {
        var manager = RunManager.Instance;
        var original = manager.PlayerChoiceSynchronizer;
        using var sync = new PlayerChoiceSynchronizer(new NetReplayGameService(state.Players[0].NetId), state.RunState);
        sync.FastForwardChoiceIds(original.ChoiceIds.ToList());
        var service = typeof(RunManager).GetProperty(nameof(RunManager.PlayerChoiceSynchronizer))!;
        int turn = state.Players[0].PlayerCombatState!.TurnNumber;
        var ids = state.Players.Select((p, i) => (p, id: sync.ChoiceIds.ElementAtOrDefault(i))).ToDictionary(row => row.p, row => row.id);
        bool previous = TestFlags.ShouldSendResumeForRemotePlayers;
        service.SetValue(manager, sync);
        TestFlags.ShouldSendResumeForRemotePlayers = true;
        try
        {
            foreach (var p in state.Players) manager.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(p, turn));
            while (order.Any(p => sync.ChoiceIds.ElementAtOrDefault(state.Players.ToList().IndexOf(p)) <= ids[p]))
            { EnsureWithinDeadline(); await NextFrameAsync(); }
            foreach (var p in order)
            {
                var selected = await answer(p);
                sync.ReceiveReplayChoice(p, ids[p]++, PlayerChoiceResult.FromMutableCombatCards(selected).ToNetData());
            }
            while (state.Players.Any(p => p.PlayerCombatState!.TurnNumber <= turn || p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
            { EnsureWithinDeadline(); await NextFrameAsync(); }
        }
        finally { TestFlags.ShouldSendResumeForRemotePlayers = previous; service.SetValue(manager, original); }
    }
}
