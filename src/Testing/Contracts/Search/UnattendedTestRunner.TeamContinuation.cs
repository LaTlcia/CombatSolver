using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamContinuationAsync(CombatState state)
    {
        var owner = state.Players[0];
        var ally = state.Players[1];
        var enemy = state.Enemies.Single();
        var manager = RunManager.Instance;
        var save = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!save.SeenFtue("shuffle_ftue")) save.MarkFtueAsComplete("shuffle_ftue");
        foreach (var p in state.Players)
        {
            await ClearPlayerPilesAsync(p);
            await InjectCardAsync(state, p, new() { CardId = "DEFEND_IRONCLAD", Pile = "Draw", Count = 7 });
        }
        enemy.SetCurrentHpInternal(75);
        async Task Play(CardModel card, bool self = false)
        {
            var action = new PlayCardAction(card, self ? null : enemy);
            manager.ActionQueueSynchronizer.RequestEnqueue(action);
            await action.CompletionTask;
            if (action.Exception != null) throw new InvalidOperationException("Native test card failed", action.Exception);
            await manager.ActionExecutor.FinishedExecutingActions();
        }
        async Task End(Player seat)
        {
            var action = new EndPlayerTurnAction(seat, seat.PlayerCombatState!.TurnNumber);
            manager.ActionQueueSynchronizer.RequestEnqueue(action);
            await action.CompletionTask;
            await manager.ActionExecutor.FinishedExecutingActions();
        }

        if (_request.ScenarioId.EndsWith("-BURST", StringComparison.Ordinal))
        {
            var defend = (await InjectCardAsync(state, owner, new() { CardId = "DEFEND_IRONCLAD" })).Single();
            var dance = (await InjectCardAsync(state, owner, new() { CardId = "BLADE_DANCE" })).Single();
            SetEnergy(owner, 3);
            using var journal = new TeamActionJournal(state);
            var start = TeamDecisionRoot.Capture(state);
            var sim = start.NativeRoot!;
            List<TeamAction> route = [];
            foreach (string id in new[] { "DEFEND_IRONCLAD", "BLADE_DANCE", "SHIV", "SHIV", "SHIV" })
            {
                var choice = sim.Successors(default, actorFilter: owner.NetId).First(a => a.Action.ItemId == id);
                route.Add(choice.Action);
                sim = choice.Branch;
            }
            route.AddRange(sim.EndingPlayers().Select(id => new TeamAction(id, "End", "", null)));
            var terminal = sim.EndRoundSuccessors(default, []).First().Branch;
            var original = new TeamSearchResult(route.ToArray(), terminal.Members(), null, false, terminal.Won, 0)
                { Terminal = terminal.TerminalOutcome.HasValue, RemainingEnemyHp = terminal.EnemyHp, TurnsAdvanced = 1 };
            async Task Batch(IEnumerable<CardModel> cards, bool self)
            {
                var batch = cards.Select(c => new PlayCardAction(c, self ? null : enemy)).ToArray();
                foreach (var action in batch) manager.ActionQueueSynchronizer.RequestEnqueue(action);
                await Task.WhenAll(batch.Select(a => a.CompletionTask));
                await manager.ActionExecutor.FinishedExecutingActions();
                if (batch.Any(a => a.Exception != null)) throw new InvalidOperationException("Native action batch failed.");
            }
            (TeamDecisionRoot Root, TeamSearchResult Result) Verify(int count)
            {
                var inputs = journal.Since(0)!;
                if (inputs.Length != count || !inputs.Select(e => e.Action).SequenceEqual(route.Take(count)))
                    throw new InvalidOperationException("Native queued receipts differ from planned target, seat or hand slot: " +
                        string.Join(",", inputs.Select(e => $"{e.Action.ItemId}@{e.Action.Slot}->{e.Action.TargetId}")));
                var actual = TeamDecisionRoot.Capture(state);
                var resumed = TeamRouteContinuation.TryResume(start, actual, original, inputs, new(), default,
                    out var reason, out var tried);
                if (reason != "exact" || tried != 1 || resumed == null || !resumed.Actions.SequenceEqual(route.Skip(count)) ||
                    !TeamPotionSearch.TryReplay(actual, resumed.Actions, out _))
                    throw new InvalidOperationException($"Burst did not retain the exact playable suffix after {count} cards: {reason}/{tried}.");
                return (actual, resumed);
            }
            await Batch([defend, dance], self: true);
            var checkpoint = Verify(2);
            await Batch(owner.PlayerCombatState!.Hand.Cards.Where(c => c.Id.Entry == "SHIV").Take(2), self: false);
            var end = Verify(4);
            // The second burst only needs to replay the unconsumed actions from the new root.
            // Its budget is too small to retrace the original generated-card sequence.
            var shortReplay = TeamRouteContinuation.TryResume(checkpoint.Root, end.Root, checkpoint.Result,
                journal.Since(2)!, new(), default, out var shortMode, out _, workLimit: end.Result.Actions.Length);
            if (shortReplay == null || shortMode != "exact" || !shortReplay.Actions.SequenceEqual(end.Result.Actions))
                throw new InvalidOperationException("A verified checkpoint was rescanned after a second burst.");
            _completedChecks.Add("TeamContinuation:queued self and targeted cards, duplicate generated copies, exact suffix and native receipts");

            // Queue two printed copies in the other physical order, as in the Kin encounter.
            await ClearPlayerPilesAsync(owner);
            var guards = (await InjectCardAsync(state, owner, new() { CardId = "DEFEND_IRONCLAD", Count = 2 })).ToArray();
            await InjectCardAsync(state, owner, new() { CardId = "BLADE_DANCE" });
            SetEnergy(owner, 3);
            var source = TeamDecisionRoot.Capture(state);
            var reorderedSim = source.NativeRoot!;
            var opening = new List<TeamAction>();
            foreach (var id in new[] { "DEFEND_IRONCLAD", "DEFEND_IRONCLAD", "BLADE_DANCE", "SHIV", "SHIV", "SHIV" })
            {
                var edge = reorderedSim.Successors(default, actorFilter: owner.NetId).First(a => a.Action.ItemId == id);
                opening.Add(edge.Action);
                reorderedSim = edge.Branch;
            }
            opening.AddRange(reorderedSim.EndingPlayers().Select(id => new TeamAction(id, "End", "", null)));
            var expected = reorderedSim.EndRoundSuccessors(default, []).First().Branch;
            long cursor = journal.Position;
            await Batch(guards.Reverse(), self: true);
            var newRoot = TeamDecisionRoot.Capture(state);
            var newResult = TeamRouteContinuation.TryResume(source, newRoot, original with
                { Actions = opening.ToArray(), Members = expected.Members(), RemainingEnemyHp = expected.EnemyHp },
                journal.Since(cursor)!, new(), default, out var reorderedMode, out int tries);
            if (reorderedMode != "reordered" || tries != 1 || newResult?.RemainingEnemyHp != expected.EnemyHp ||
                !newResult.Actions.SequenceEqual(opening.Skip(2)) || !TeamPotionSearch.TryReplay(newRoot, newResult.Actions, out _))
                throw new InvalidOperationException($"Reordered physical copies lost a later generated-card segment: {reorderedMode}/{tries}.");
            _completedChecks.Add("TeamContinuation:two physical Defends reversed in one native queue, generated suffix retained and verified");
            return;
        }

        if (_request.ScenarioId.EndsWith("-HISTORY", StringComparison.Ordinal))
        {
            await InjectRelicAsync(owner, new() { RelicId = "HISTORY_COURSE" });
            var attack = (await InjectCardAsync(state, owner, new() { CardId = "STRIKE_IRONCLAD" })).Single();
            await Play(attack);
            var root = TeamDecisionRoot.Capture(state);
            var simulated = root.NativeRoot!.EndRoundSuccessors(default, []).Single().Branch;
            var historyPrediction = state.Players.Select(p => CaptureSimulated(simulated.Simulator,
                (SimulatedCombatState)simulated.Simulator.State.CombatState, p, enemy, false)).ToArray();
            int turn = owner.PlayerCombatState!.TurnNumber;
            foreach (var p in state.Players) await End(p);
            while (state.Players.Any(p => p.PlayerCombatState!.TurnNumber <= turn ||
                p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
            { EnsureWithinDeadline(); await NextFrameAsync(); }
            for (int i = 0; i < state.Players.Count; i++)
                AssertSnapshotEqual(historyPrediction[i], CaptureActual(state, state.Players[i], enemy, false),
                    "TeamContinuationHistoryCourse", $"P{i+1}");
            _completedChecks.Add("TeamContinuation:HistoryCourse:manualAttackThenFreshRootEnd:nativeBothSeats");
            return;
        }

        var bash = (await InjectCardAsync(state, owner, new() { CardId = "BASH" })).Single();
        var guard = (await InjectCardAsync(state, owner, new() { CardId = "DEFEND_IRONCLAD" })).Single();
        var strikes = (await InjectCardAsync(state, owner, new() { CardId = "STRIKE_IRONCLAD", Count = 2 })).ToArray();
        var allyStrike = (await InjectCardAsync(state, ally, new() { CardId = "STRIKE_IRONCLAD" })).Single();
        var potion = InjectPotionForTest(owner, "ENERGY_POTION");
        SetEnergy(owner, 2);
        var old = TeamDecisionRoot.Capture(state);
        var branch = old.NativeRoot!;
        var actions = new List<TeamAction>();
        void Pick(Player p, string item, uint? target, bool last = false)
        {
            var steps = branch.Successors(default, actorFilter: p.NetId).Where(e => e.Action.ItemId == item &&
                (target == null || target == e.Action.TargetId));
            var chosen = last ? steps.Last() : steps.First();
            actions.Add(chosen.Action);
            branch = chosen.Branch;
        }
        Pick(owner, "BASH", enemy.CombatId);
        Pick(ally, "STRIKE_IRONCLAD", enemy.CombatId);
        Pick(owner, "ENERGY_POTION", owner.Creature.CombatId);
        Pick(owner, "STRIKE_IRONCLAD", enemy.CombatId, last: true);
        actions.AddRange(branch.EndingPlayers().Select(id => new TeamAction(id, "End", "", null)));
        var predicted = branch.EndRoundSuccessors(default, []).Single().Branch;
        var previous = new TeamSearchResult(actions.ToArray(), predicted.Members(), null, false, predicted.Won, 0)
        { Terminal = predicted.TerminalOutcome.HasValue, RemainingEnemyHp = predicted.EnemyHp, TurnsAdvanced = 1 };
        int round = old.NativeRoot!.RoundNumber;
        TeamObservedAction witness = new(actions[1], old.PhysicalId(allyStrike), round);
        await Play(allyStrike);
        var current = TeamDecisionRoot.Capture(state);
        var moved = TeamRouteContinuation.TryResume(old, current, previous, [witness], new(), default, out var mode, out int attempts);
        if (moved == null || mode != "reordered" || attempts != 1 || moved.Actions.Length != actions.Count - 1 ||
            moved.RemainingEnemyHp != previous.RemainingEnemyHp + 3 || moved.Complete)
            throw new InvalidOperationException($"Vulnerable timing mismatch: {mode}/{attempts}, HP {moved?.RemainingEnemyHp}/{previous.RemainingEnemyHp}.");
        int guardSlot = owner.PlayerCombatState!.Hand.Cards.ToList().IndexOf(guard);
        var guardAction = new TeamAction(owner.NetId, "Card", "DEFEND_IRONCLAD", owner.Creature.CombatId, guardSlot);
        TeamObservedAction extra = new(guardAction, current.PhysicalId(guard), round);
        await Play(guard, self:true);
        var changed = TeamDecisionRoot.Capture(state);
        var bridged = TeamRouteContinuation.TryResume(old, changed, previous, [witness, extra], new(), default, out mode, out attempts);
        if (bridged == null || mode != "bridge" || attempts < 2 || bridged.Actions[0].ItemId != "ENERGY_POTION" ||
            bridged.Actions[2].Slot != 1 || bridged.RemainingEnemyHp != moved.RemainingEnemyHp)
            throw new InvalidOperationException($"Physical relocation or bounded energy bridge failed: {mode}/{attempts}/{bridged?.Actions.ElementAtOrDefault(2)?.Slot}.");
        var protect = new TeamSearchOptions { PotionDirectives = [new(owner.NetId, owner.GetPotionSlotIndex(potion),
            "ENERGY_POTION", SolverPotionDirective.Disabled)] };
        var protectedRoute = TeamRouteContinuation.TryResume(old, changed, previous, [witness, extra], protect, default, out _, out _);
        if (protectedRoute?.Actions.Any(a => a.ItemId == "ENERGY_POTION") == true)
            throw new InvalidOperationException("Bridge used a protected potion.");
        try
        {
            TeamRouteContinuation.TryResume(old, changed, previous, [witness], new(), new CancellationToken(true), out _, out _);
            throw new InvalidOperationException("Bridge ignored cancellation.");
        }
        catch (OperationCanceledException) { }

        var used = bridged.Actions[0];
        potion.EnqueueManualUse(owner.Creature);
        while (owner.PotionSlots.Contains(potion)) { EnsureWithinDeadline(); await NextFrameAsync(); }
        await manager.ActionExecutor.FinishedExecutingActions();
        var afterUse = TeamDecisionRoot.Capture(state);
        var exact = TeamRouteContinuation.TryResume(changed, afterUse, bridged, [new(used, null, round)], new(), default, out mode, out _);
        if (exact == null || mode != "exact" || exact.Members.Any(m => m.PotionsUsed.Length > 0))
            throw new InvalidOperationException("Sequential replay charged a previously used bottle.");
        var zero = TeamRouteContinuation.TryResume(afterUse, afterUse, exact, [], new(), default, out mode, out _);
        if (zero == null || mode != "exact")
            throw new InvalidOperationException("Same phase net-zero journal did not validate the entire old suffix.");
        if (TeamRouteContinuation.TryResume(afterUse, afterUse, exact, [],
                new(), default, out mode, out _, workLimit: 1) != null || mode != "budget")
            throw new InvalidOperationException("Continuation ignored the directed transition limit.");

        var fullActions = exact.Actions.Concat(state.Players.Select(p => new TeamAction(p.NetId, "End", "", null))).ToArray();
        var longRoute = exact with { Actions = fullActions, TurnsAdvanced = 2 };
        if (!TeamPotionSearch.TryReplay(afterUse, fullActions, out _))
            throw new InvalidOperationException("Cross-phase source route did not verify.");
        var sequence = new List<TeamObservedAction>();
        foreach (var a in exact.Actions)
        {
            if (a.Kind == "End")
            {
                // Native FakeMultiplayer advances on the first ready player. Two independent
                // clients exercise separately readying and undoing; record only the real input here.
                sequence.Add(new(a, null, round));
                await End(state.Players.Single(p => p.NetId == a.ActorId));
                break;
            }
            var chosen = owner.PlayerCombatState!.Hand.Cards[a.Slot!.Value];
            sequence.Add(new(a, afterUse.PhysicalId(chosen), round));
            await Play(chosen);
        }
        while (state.RoundNumber <= round || state.Players.Any(p => p.PlayerCombatState!.Phase != PlayerTurnPhase.Play))
        { EnsureWithinDeadline(); await NextFrameAsync(); }
        var newPhase = TeamDecisionRoot.Capture(state);
        if (TeamRouteContinuation.TryResume(afterUse, newPhase, exact, sequence.ToArray(), new(), default, out mode, out _) != null ||
            mode != "consumed")
            throw new InvalidOperationException("A finished shared first-phase prefix grew an invented next phase.");
        var afterRound = TeamRouteContinuation.TryResume(afterUse, newPhase, longRoute, sequence.ToArray(), new(), default, out mode, out _);
        if (afterRound == null || mode != "reordered" || afterRound.TurnsAdvanced != 1 ||
            afterRound.Actions.Length != state.Players.Count || afterRound.Actions.Any(a => a.Kind != "End") ||
            !TeamPotionSearch.TryReplay(newPhase, afterRound.Actions, out _))
            throw new InvalidOperationException($"Cross-phase continuation failed: {mode}.");
        _completedChecks.Add("TeamContinuation:reorderedBashChangesDamage=3:energyBridge:physicalDuplicate:protectedPotion:spentBottle:afterUse:multiReceipt:crossPhase:consumed:netZero:workLimit");
    }
}
