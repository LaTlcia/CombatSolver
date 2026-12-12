using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    // Exhaustive small-fixture oracle, scored at the end of the first enemy phase.
    // This preserves the original horizon of the guard, Strength, Fairy and Ambergris contracts.
    private static TeamSearchResult TeamOpeningOracle(TeamDecisionRoot root, int phaseLimit = 1, bool victoryOnly = false)
    {
        using var isolate = SimulationNotificationIsolation.Enter();
        var actions = new List<TeamAction>();
        TeamSearchResult? best = null;
        (int Deaths, int Loss, int EnemyHp, int Potions, int Length)? score = null;
        int visits = 0;
        void Retain(TeamNativePotionBranch state, int phases)
        {
            if (victoryOnly && !state.Won) return;
            var members = state.Members();
            var rank = (members.Count(m => m.HpAfter == 0), members.Sum(m => m.HpLost),
                state.EnemyHp, members.Sum(m => m.PotionsUsed.Length), actions.Count);
            if (score != null && rank.CompareTo(score.Value) >= 0) return;
            score = rank;
            best = new(actions.ToArray(), members, null, true, state.Won, 0)
            { Terminal = state.TerminalOutcome.HasValue, RemainingEnemyHp = state.EnemyHp, TurnsAdvanced = phases };
        }
        void Walk(TeamNativePotionBranch state, int phases)
        {
            if (++visits > 20000) throw new InvalidOperationException("Opening oracle exceeded its small-fixture limit.");
            if (state.TerminalOutcome.HasValue || state.Members().All(p => p.HpAfter == 0)) { Retain(state, phases); return; }
            int prefix = actions.Count;
            var ends = state.EndingPlayers();
            if (ends.Length != 0)
                foreach (var (choices, outcome) in state.EndRoundSuccessors(default))
                {
                    var close = ends.Select(a => new TeamAction(a, "End", "", null)).ToArray();
                    close[^1] = close[^1] with { Choices = choices };
                    actions.AddRange(close);
                    if ((outcome.AtExtraTurnStart || phases + 1 < phaseLimit) && !outcome.TerminalOutcome.HasValue)
                        Walk(outcome, phases + 1);
                    else Retain(outcome, phases + 1);
                    actions.RemoveRange(prefix, actions.Count - prefix);
                }
            foreach (var (action, child) in state.Successors(default))
            {
                actions.Add(action);
                int depth = phases + (child.LastActionAdvancedPhase ? 1 : 0);
                if (depth >= phaseLimit && !child.AtExtraTurnStart) Retain(child, depth);
                else Walk(child, depth);
                actions.RemoveAt(prefix);
            }
        }
        Walk(root.NativeRoot!, 0);
        return (best ?? throw new InvalidOperationException("No settled opening outcome.")) with { Transitions = visits };
    }

    private static void AssertTeamReplay(TeamDecisionRoot root, TeamSearchResult plan)
    {
        if (plan.Members.Length == 0 || !TeamPotionSearch.TryReplayDetailed(root, plan.Actions,
            out var observed, out bool won, out bool terminal) || won != plan.Won || terminal != plan.Terminal
            || observed.Length != plan.Members.Length || observed.Any(m => !plan.Members.Any(p =>
                p.PlayerId == m.PlayerId && p.HpLost == m.HpLost && p.HpAfter == m.HpAfter && p.PotionsUsed.SequenceEqual(m.PotionsUsed))))
            throw new InvalidOperationException($"Team replay disagrees: {plan.Boundary} (win={plan.Won}, terminal={plan.Terminal}).");
    }

    private async Task AssertTeamSupportEffectsAsync(CombatState combat)
    {
        var owner = combat.Players[0];
        var ally = combat.Players[1];
        var enemy = combat.Enemies.Single();
        SetEnergy(owner, 12);
        SetEnergy(ally, 3);
        foreach (var id in new[] { "ENSEMBLE", "KNOCKDOWN", "STRIKE_IRONCLAD" })
            await InjectCardAsync(combat, owner, new() { CardId = id });
        await InjectCardAsync(combat, ally, new() { CardId = "STRIKE_IRONCLAD", Count = 4 });
        await InjectPowerAsync(combat, ally, new() { PowerId = "ONE_TWO_PUNCH_POWER", Target = "Player", Amount = 1 });
        var branch = TeamNativePotionBranch.Capture(combat);
        var plays = new[] { (owner, "ENSEMBLE", 3), (owner, "KNOCKDOWN", 3), (owner, "STRIKE_IRONCLAD", 1) }
            .Concat(Enumerable.Range(0, 5).Select(index => (ally, "STRIKE_IRONCLAD", index == 4 ? 1 : 0)));
        int count = 4;
        foreach (var (player, id, cost) in plays)
        {
            var hand = player.PlayerCombatState!.Hand.Cards;
            var card = hand.First(c => c.Id.Entry == id);
            bool self = id == "ENSEMBLE";
            var target = self ? player.Creature : enemy;
            var step = new TeamAction(player.NetId, "Card", id, target.CombatId, hand.ToList().IndexOf(card));
            branch = branch.Successors(default, step).Single().Branch;
            int before = player.PlayerCombatState.Energy;
            int enemyBefore = enemy.CurrentHp;
            var live = new PlayCardAction(card, self ? null : target);
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(live);
            await live.CompletionTask;
            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
            if (player == ally) count = Math.Max(0, count - 1);
            var sim = branch.Simulator;
            var shadow = (SimulatedCombatState)sim.State.CombatState;
            if (before - player.PlayerCombatState.Energy != cost || sim.State.GetPlayerCombatState(player).Energy != player.PlayerCombatState.Energy ||
                (owner.Creature.GetPower<EnsemblePower>()?.Amount ?? 0) != count || shadow.GetAmount<EnsemblePower>(owner.Creature) != count ||
                enemy.CurrentHp != sim.State.GetCreature(enemy).CurrentHp ||
                (id == "STRIKE_IRONCLAD" && enemyBefore - enemy.CurrentHp != (player == owner ? 6 : count == 3 ? 24 : 12)))
                throw new InvalidOperationException($"Support effect diverged after seat {player.NetId} played {id}: native energy {before}/{player.PlayerCombatState.Energy}, ally charges {count} and damage {enemyBefore - enemy.CurrentHp}.");
        }
        _completedChecks.Add("TeamSupport:ensembleOwnerPays:replayedAllyAttackOneCharge:fourFreeAlliedCards:fifthPays:knockdownOnlyOtherSeat");
    }

    private async Task AssertTeamArrowsAsync(CombatState combat)
    {
        var enemy = combat.Enemies.Single();
        foreach (var member in combat.Players)
            await InjectCardAsync(combat, member, new() { CardId = "FOOLISH_SHOT", Count = 2 });
        MegaCrit.Sts2.Core.Commands.ArrowCmd.GainArrowSlot(combat.Players[0]);
        var branch = TeamDecisionRoot.Capture(combat).NativeRoot!;
        var shooters = new[] { combat.Players[0], combat.Players[1], combat.Players[0] };
        var counts = new Dictionary<ulong, int>();
        foreach (var shooter in shooters)
        {
            var card = shooter.PlayerCombatState!.Hand.Cards.First(c => c.Id.Entry == "FOOLISH_SHOT");
            var route = new TeamAction(shooter.NetId, "Card", card.Id.Entry, enemy.CombatId, shooter.PlayerCombatState.Hand.Cards.ToList().IndexOf(card));
            var last = branch;
            branch = branch.Successors(default, route).Single(s => s.Action == route).Branch;
            var play = new PlayCardAction(card, enemy);
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(play);
            await play.CompletionTask;
            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
            counts[shooter.NetId] = counts.GetValueOrDefault(shooter.NetId) + 1;
            var restored = TeamDecisionRoot.Capture(combat).NativeRoot!;
            foreach (var member in combat.Players)
            {
                var native = enemy.GetPowerInstances<ImpaledPower>().SingleOrDefault(p => p.Applier == member.Creature);
                int expected = counts.GetValueOrDefault(member.NetId);
                var predicted = branch.Simulator.ImpaledBy(enemy, member);
                var recaptured = restored.Simulator.ImpaledBy(enemy, member);
                if ((native?.Arrows.Count ?? 0) != expected || (predicted?.Arrows.Count ?? 0) != expected ||
                    (recaptured?.Arrows.Count ?? 0) != expected || predicted?.Amount != native?.Amount ||
                    (last.Simulator.ImpaledBy(enemy, member)?.Arrows.Count ?? 0) != expected - (member == shooter ? 1 : 0))
                    throw new InvalidOperationException($"Impaled mismatch for seat {member.NetId} after {shooter.NetId} shot; expected={expected}, native={native?.Arrows.Count}/{native?.Amount}, predicted={predicted?.Arrows.Count}/{predicted?.Amount}, recaptured={recaptured?.Arrows.Count}, parent={last.Simulator.ImpaledBy(enemy, member)?.Arrows.Count}, slots={member.PlayerCombatState!.Arrows.Count}.");
            }
        }
        var predictedState = (SimulatedCombatState)branch.Simulator.State.CombatState;
        foreach (var shooter in shooters)
        {
            await MegaCrit.Sts2.Core.Commands.PowerCmd.Apply<OblivionPower>(new ThrowingPlayerChoiceContext(), enemy, 2, shooter.Creature, null);
            predictedState.Apply<OblivionPower>(enemy, 2, shooter.Creature);
        }
        foreach (var member in combat.Players)
        {
            var actual = enemy.GetPowerInstances<OblivionPower>().Single(p => p.Applier == member.Creature);
            var predicted = predictedState.EffectivePowers().OfType<OblivionPower>().Single(p => p.Owner == enemy && p.Applier == member.Creature);
            if (actual.Amount != predicted.Amount)
                throw new InvalidOperationException($"Oblivion stacked differently for seat {member.NetId}: {actual.Amount}/{predicted.Amount}.");
        }
        _completedChecks.Add("TeamArrows:twoShooters:threeShots:distinctAppliers:rootRecapture:forkIsolation:oblivionStacking");
    }

    private async Task AssertTeamWorkerAsync(CombatState combat)
    {
        var remote = combat.Players[1];
        var action = new PlayCardAction(remote.PlayerCombatState!.Hand.Cards.Single(), combat.Enemies.Single());
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(action);
        await action.CompletionTask;
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!saves.SeenFtue("shuffle_ftue")) saves.MarkFtueAsComplete("shuffle_ftue");
        int turn = remote.PlayerCombatState.TurnNumber;
        // Single-process fixtures have no remote network service to emit P2's automatic
        // ready event. Record the same native action that P2 sends in a real room.
        var manager = RunManager.Instance;
        void JoinReady(GameAction queued)
        {
            if (queued is ReadyToBeginEnemyTurnAction && queued.OwnerId != remote.NetId)
                manager.ActionQueueSynchronizer.RequestEnqueue(new ReadyToBeginEnemyTurnAction(remote, null));
        }
        manager.ActionQueueSet.ActionEnqueued += JoinReady;
        try
        {
            foreach (var seat in combat.Players)
                manager.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(seat, turn));
            while (combat.Players.Any(p => p.PlayerCombatState!.TurnNumber <= turn || p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
            {
                EnsureWithinDeadline();
                await NextFrameAsync();
            }
        }
        finally { manager.ActionQueueSet.ActionEnqueued -= JoinReady; }
        await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
        var root = TeamDecisionRoot.Capture(combat);
        var request = TeamWorkerPortfolio.Capture(combat, root) ?? throw new InvalidOperationException(
            $"Missing worker or replay: available={WorkerProcess.Available}, recording={RunManager.Instance.CombatReplayWriter.IsRecordingReplay}");
        TeamSearchResult? witness = null;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var usage = await TeamWorkerPortfolio.RunAsync(request, 1, 100, TimeSpan.FromSeconds(60), 37,
            candidate =>
            {
                AssertTeamReplay(root, candidate);
                if (witness == null || TeamAdviceSearch.Compare(candidate, witness) < 0) witness = candidate;
            }, stop.Token);
        if (usage.Started != 1 || usage.Transitions is <= 0 or > 100 || witness == null)
        {
            // Only emitted by this isolated test for reproducing a failed native worker restoration.
            string path = Godot.ProjectSettings.GlobalizePath("user://team-worker-diagnostic.json");
            File.WriteAllBytes(path, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(request with { Nodes=100, TimeMs=20000, Seed=37 }));
            throw new InvalidOperationException($"No replayed child candidate. Children={usage.Started}; transitions={usage.Transitions}; probe={path}");
        }
        _completedChecks.Add($"TeamWorker:crossSeatInput:pastEnemyTurn:rootMatch:localReplay:children={usage.Started}:work={usage.Transitions}:members={witness.Members.Length}");
        var options = TeamSearchOptions.Default;
        var incumbent = witness.Won ? witness : await Task.Run(() => TeamAdviceSearch.SearchConfigured(root,
            20000, TimeSpan.FromSeconds(8), stop.Token, null, 53, options, null, 16));
        if (!incumbent.Won || incumbent.Members.Any(member => member.HpAfter <= 0))
            throw new InvalidOperationException($"Missing all-survivor worker fixture route; turns={incumbent.TurnsAdvanced}, remaining={incumbent.RemainingEnemyHp}, boundary={incumbent.Boundary}.");
        AssertTeamReplay(root, incumbent);
        var limited = request with { Options = options with { MaxPhases = 1, MaxActionsPerSeat = 1, ChoiceWidth = 1 },
            Incumbent = incumbent.Actions };
        TeamSearchResult? refined = null;
        var warmUsage = await TeamWorkerPortfolio.RunAsync(limited, 1, 300, TimeSpan.FromSeconds(40), 73,
            candidate =>
            {
                AssertTeamReplay(root, candidate);
                if (!candidate.Won || TeamAdviceSearch.Compare(candidate, incumbent) > 0)
                    throw new InvalidOperationException("Native worker lost its host-verified incumbent.");
                refined = candidate;
            }, stop.Token);
        if (warmUsage.Started != 1 || warmUsage.UnreportedQuota != 0 || warmUsage.Transitions is <= 0 or > 300 ||
            refined is not { RestoredSteps: > 0 } || refined.ActionLimitHits + refined.PhaseLimitHits == 0)
            throw new InvalidOperationException($"Warm native worker did not restore or enforce the limits: work={warmUsage}, restored={refined?.RestoredSteps}, limits={refined?.ActionLimitHits}/{refined?.PhaseLimitHits}.");
        _completedChecks.Add($"TeamWorker:warmReplay:restored={refined.RestoredSteps}:limits={refined.ActionLimitHits}/{refined.PhaseLimitHits}:work={warmUsage.Transitions}:localReplay");
    }

    private async Task AssertTeamMultiroundAsync(CombatState combat)
    {
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!saves.SeenFtue("shuffle_ftue")) saves.MarkFtueAsComplete("shuffle_ftue");
        var enemy = combat.Enemies.Single();
        enemy.SetCurrentHpInternal(26);
        var root = TeamDecisionRoot.Capture(combat);
        List<TeamSearchResult> updates = [];
        var plan = await Task.Run(() => TeamAdviceSearch.SearchAdaptive(root, 2000, TimeSpan.FromSeconds(3),
            default, updates.Add, seed: 17));
        if (!plan.Won || !plan.Terminal || plan.TurnsAdvanced == 0 || !plan.Actions.Any(a => a.Kind == "End")
            || updates.Count == 0 || !updates[^1].Actions.SequenceEqual(plan.Actions))
            throw new InvalidOperationException($"Expected a verified two-turn win: {plan.Boundary} (round={plan.TurnsAdvanced}, work={plan.Transitions}).");
        foreach (var update in updates) AssertTeamReplay(root, update);
        for (int i = 1; i < updates.Count; i++)
            if (TeamAdviceSearch.Compare(updates[i], updates[i - 1]) >= 0)
                throw new InvalidOperationException("Published solution did not improve.");
        var exact = TeamOpeningOracle(root, phaseLimit: 2, victoryOnly: true);
        if (TeamAdviceSearch.Compare(plan, exact) != 0)
            throw new InvalidOperationException("Team ILS disagreed with exhaustive two-round victory cost.");
        AssertTeamReplay(root, plan);
        if (TeamOpeningOracle(root).Won) throw new InvalidOperationException("Fixture admitted an earlier lethal.");
        var manager = RunManager.Instance;
        using var ledger = new TeamHealthLedger(combat);
        void OnKill(MegaCrit.Sts2.Core.Entities.Creatures.Creature _) => ledger.Freeze();
        enemy.Died += OnKill;
        try
        {
            for (int i = 0; i < plan.Actions.Length; i++)
            {
                var action = plan.Actions[i];
                var actor = combat.Players.Single(p => p.NetId == action.ActorId);
                if (action.Kind == "End")
                {
                    int turn = actor.PlayerCombatState!.TurnNumber;
                    int ends = 0;
                    while (i < plan.Actions.Length && plan.Actions[i].Kind == "End" && ends < combat.Players.Count)
                    {
                        var seat = plan.Actions[i++].ActorId;
                        var member = combat.Players.Single(p => p.NetId == seat);
                        manager.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(member, turn));
                        ends++;
                    }
                    i--;
                    while (combat.Players.Any(p => p.PlayerCombatState?.Phase != PlayerTurnPhase.Play ||
                             p.PlayerCombatState.TurnNumber <= turn)) { EnsureWithinDeadline(); await NextFrameAsync(); }
                }
                else
                {
                    var card = actor.PlayerCombatState!.Hand.Cards[action.Slot!.Value];
                    var target = combat.Creatures.Single(c => c.CombatId == action.TargetId);
                    var play = new PlayCardAction(card, target);
                    manager.ActionQueueSynchronizer.RequestEnqueue(play);
                    await play.CompletionTask;
                }
            }
        }
        finally { enemy.Died -= OnKill; }
        if (!enemy.IsDead) throw new InvalidOperationException("Full team route did not kill the enemy.");
        ledger.Verify(plan.Members);
        if (!TeamPotionSearch.TryReplayFirstPhase(root, plan.Actions, out var firstCosts, out int count, default)
            || count <= 0 || count >= plan.Actions.Length
            || !TeamPotionSearch.TryReplayDetailed(root, plan.Actions[..count], out var checkedCosts,
                out bool earlyWin, out bool earlyEnd)
            || earlyWin || earlyEnd || !firstCosts.Zip(checkedCosts).All(pair =>
                pair.First.PlayerId == pair.Second.PlayerId && pair.First.HpAfter == pair.Second.HpAfter &&
                pair.First.HpLost == pair.Second.HpLost && pair.First.PotionsUsed.SequenceEqual(pair.Second.PotionsUsed)))
            throw new InvalidOperationException("Shared prefix did not reproduce the first complete player phase.");
        _completedChecks.Add($"TeamIls:SharedFirstPhase:{count}");
        _completedChecks.Add($"TeamIls:VerifiedMultiround:ExhaustiveTwoPhaseOptimal:phases={plan.TurnsAdvanced}:updates={updates.Count}:work={plan.Transitions}:loss={string.Join(",",plan.Members.Select(m => m.HpLost))}");
    }
}
