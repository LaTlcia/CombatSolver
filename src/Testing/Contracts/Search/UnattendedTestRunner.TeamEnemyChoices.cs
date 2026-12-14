using MegaCrit.Sts2.Core.Combat;
using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.TestSupport;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamDownedCompostAsync(CombatState state)
    {
        await AddMonsterForTestAsync(state, "FuzzyWurmCrawler", null);
        var down = state.Players[2];
        foreach (var p in state.Players) SetEnergy(p, 0);
        await InjectPowerAsync(state, state.Players[0], new() { Target = "Player", Applier = "Player", PowerId = "COMPOST_POWER", Amount = 2 });
        await InjectPowerAsync(state, down, new() { Target = "Player", Applier = "Player", PowerId = "VULNERABLE_POWER" });
        down.Creature.SetCurrentHpInternal(0);
        down.DeactivateHooks();
        var before = ContinuationStamp.CaptureLive(state);
        var branch = TeamNativePotionBranch.Capture(state);
        var sim = branch.Simulator;
        var shadow = (SimulatedCombatState)sim.State.CombatState;
        if (!shadow.PowersForContinuation().Any(p => p.Owner == down.Creature && p.Id.Entry == "VULNERABLE_POWER") ||
            shadow.IterateHookListeners().OfType<MegaCrit.Sts2.Core.Models.PowerModel>().Any(p => p.Owner == down.Creature) ||
            branch.EndingPlayers().Contains(down.NetId) || ContinuationStamp.CaptureLive(state) != before)
            throw new InvalidOperationException("Downed physical powers or inactive hook membership differ from native.");
        var revived = sim.Fork();
        revived.State.GetCreature(down.Creature).CurrentHp = 1;
        if (!((SimulatedCombatState)revived.State.CombatState).HasRevivedRootPlayer(revived))
            throw new InvalidOperationException("A revived initially downed member needs new live hooks.");
        var enemy = state.Enemies[0];
        using (SimulationNotificationIsolation.Enter())
        {
            if (!sim.Kill(enemy, force: true) || !CorePowerSupport.ApplyEnemyDeathPowers(sim, shadow, shadow.KnownEnemies, new HashSet<uint>()))
                throw new InvalidOperationException("Unexpected Compost enemy death boundary.");
        }
        await MegaCrit.Sts2.Core.Commands.CreatureCmd.Kill(enemy, force: true);
        await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
        for (int i = 0; i < state.Players.Count; i++)
        {
            var p = state.Players[i];
            int result = sim.State.GetPlayerCombatState(p).Energy;
            if (result != p.PlayerCombatState!.Energy || result != (i == 2 ? 0 : 2))
                throw new InvalidOperationException($"Compost energy mismatch for P{i + 1}: simulated={result}, actual={p.PlayerCombatState.Energy}.");
        }
        _completedChecks.Add("DownedRoot:physicalPowerRetained:inactiveHooks:recaptureAfterRevival:CompostNativeEnergy=2/2/0");
    }

    private async Task AssertTeamRoundChoicesAsync(CombatState state)
    {
        if (_request.ScenarioId == "TEAM-POTION-JOINT-ROUND-CHOICES-AFFLICT-2") { await AssertTeamAfflictionChoicesAsync(state); return; }
        if (_request.ScenarioId == SoloPillageScenario)
        {
            await AssertSoloPillageAsync(state);
            return;
        }
        if (_request.ScenarioId == SoloOpeningChoicesScenario)
        {
            await AssertSoloOpeningChoicesAsync(state);
            return;
        }
        var mode = _request.ScenarioId["TEAM-POTION-JOINT-ROUND-CHOICES-".Length..].Split('-')[0];
        if (mode == "PASTRYKO")
        {
            await AssertTeamDownedPastryAsync(state);
            return;
        }
        if (mode == "PAELKO")
        {
            await AssertTeamDownedEyeAsync(state);
            return;
        }
        if (mode.StartsWith("RNGSTRATAGEM", StringComparison.Ordinal))
        {
            await AssertStratagemDrawBoundaryAsync(state, mode);
            return;
        }
        if (mode.StartsWith("RNG", StringComparison.Ordinal))
        {
            await AssertSharedShuffleAfterTeamChoiceAsync(state, mode);
            return;
        }
        bool ending = mode == "END";
        bool extra = mode == "EXTRA";
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!saves.SeenFtue("shuffle_ftue")) saves.MarkFtueAsComplete("shuffle_ftue");
        foreach (var p in state.Players)
        {
            await ClearPlayerPilesAsync(p);
            await InjectPowerAsync(state, p, new() { Target = "Player", Applier = "Player",
                PowerId = ending ? "STAMPEDE_POWER" : "TOOLS_OF_THE_TRADE_POWER" });
            if (extra) await InjectPowerAsync(state, p, new() { Target = "Player", Applier = "Player", PowerId = "EXTRA_TURN_POWER" });
            if (ending) await InjectCardAsync(state, p, new() { CardId = "HEADBUTT" });
            foreach (var id in new[] { "STRIKE_IRONCLAD", "DEFEND_IRONCLAD" })
                await InjectCardAsync(state, p, new() { CardId = id, Count = ending ? 1 : 4, Pile = ending ? "Discard" : "Draw" });
        }
        state.Enemies[0].SetCurrentHpInternal(Math.Max(state.Enemies[0].CurrentHp, 60));
        var root = TeamDecisionRoot.Capture(state);
        var branch = root.NativeRoot ?? throw new InvalidOperationException(root.Boundary);
        var path = branch.EndRoundSuccessors(default).FirstOrDefault(x =>
            x.Branch.LastRoundChoices.Select(c => c.Chooser).Distinct().Count() == state.Players.Count);
        if (path.Branch == null)
            throw new InvalidOperationException($"Missing team { _request.ScenarioId } choices: {branch.RoundBoundaryReason}.");
        if (path.Branch.AtExtraTurnStart != extra) throw new InvalidOperationException("Unexpected extra-turn boundary.");
        var actions = branch.EndingPlayers().Select(id => new TeamAction(id, "End", "", null)).ToArray();
        actions[^1] = actions[^1] with { Choices = path.Choices };
        if (!TeamPotionSearch.TryReplay(root, actions, out _)) throw new InvalidOperationException("Round choices failed replay.");
        var shadow = (SimulatedCombatState)path.Branch.Simulator.State.CombatState;
        var enemy = state.Enemies.Single();
        var predicted = state.Players.Select(p => CaptureSimulated(path.Branch.Simulator, shadow, p, enemy, false)).ToArray();
        var selectors = state.Players.Select(p => new PlannedCardSelector(path.Branch.LastRoundChoices.Where(c => c.Chooser == p.NetId).ToArray())).ToArray();
        var manager = RunManager.Instance;
        using var scopes = new NativeTeamChoiceScope(state.Players.Select((p, i) => manager.CardSelectorStack.PushSelector(p, selectors[i])).ToArray());
        int turn = state.Players[0].PlayerCombatState!.TurnNumber;
        foreach (var p in state.Players) manager.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(p, turn));
        while (state.Players.Any(p => p.PlayerCombatState!.TurnNumber <= turn || p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
        { EnsureWithinDeadline(); await NextFrameAsync(); }
        for (int i = 0; i < state.Players.Count; i++)
        {
            selectors[i].AssertConsumed();
            AssertSnapshotEqual(predicted[i], CaptureActual(state, state.Players[i], enemy, false), "TeamRoundChoice", _request.ScenarioId);
        }
        _completedChecks.Add($"TeamRoundChoices:{_request.ScenarioId}:allSeatsNative");
    }

    private const string SoloPillageScenario = "TEAM-POTION-JOINT-ROUND-CHOICES-PILLAGE-1";

    private async Task AssertSoloPillageAsync(CombatState state)
    {
        var player = state.Players.Single();
        var enemy = state.Enemies.Single();
        await ClearPlayerPilesAsync(player);
        await CreatureCmd.SetMaxHp(enemy, 120);
        await CreatureCmd.SetCurrentHp(enemy, 120);
        await InjectCardAsync(state, player, new() { CardId = "PILLAGE" });
        await InjectCardAsync(state, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Discard" });
        foreach (var id in new[] { "STAMPEDE_POWER", "HELLRAISER_POWER" })
            await InjectPowerAsync(state, player, new() { Target = "Player", PowerId = id });

        var damage = TeamNativePotionBranch.Capture(state).EndRoundSuccessors(default).Single().Branch;
        if (!damage.Won || damage.Simulator.HasRisk ||
            damage.Simulator.History.Count<CombatPredictionCardDrawnEntry>() <= HellraiserPower._infiniteAutoPlayCap)
            throw new InvalidOperationException("Pillage cut off a finite sequence of damaging Strikes.");

        await InjectPowerAsync(state, player, new() { Target = "Player", PowerId = "RINGING_POWER" });
        for (int count = 1; count <= 2; count++)
        {
            if (count == 2)
                await InjectCardAsync(state, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Discard" });
            var live = ContinuationStamp.CaptureLive(state);
            var root = TeamNativePotionBranch.Capture(state);
            var parent = root.PlayDigest();
            var streams = root.RngPosition();
            using (SimulationNotificationIsolation.Enter())
            {
                var fork = root.Simulator.Fork();
                fork.SimulateAutoPostPlay(player);
                if (PredictionCoverage.Collect(fork) is not
                    [{ Key: "PILLAGE.OnPlay", Reason: nameof(PredictionRiskReason.CardDrawCycle), Compensated: false }] ||
                    fork.History.Count<CombatPredictionCardDrawnEntry>() != count ||
                    fork.History.OfType<CombatPredictionCardPlayStartedEntry>().Single().Card.Id != "PILLAGE")
                    throw new InvalidOperationException("Blocked Strikes did not report a full discard cycle.");
                var capped = root.Simulator.Fork();
                capped.State.GetCreature(enemy).HpDisplay = HpDisplay.InfiniteWithNumbers;
                capped.SimulateAutoPostPlay(player);
                AssertCompletedDrawCount(capped, HellraiserPower._infiniteAutoPlayCap + count);
            }
            if (root.EndRoundSuccessors(default).Any() || root.Limits != TeamBoundaryKind.UnsupportedSemantic ||
                root.RoundBoundaryReason?.Contains("PILLAGE.OnPlay", StringComparison.Ordinal) != true ||
                root.Simulator.HasRisk || root.PlayDigest() != parent || !root.RngPosition().SequenceEqual(streams) ||
                ContinuationStamp.CaptureLive(state) != live)
                throw new InvalidOperationException($"Pillage accepted a cycle or mutated its parent: {root.RoundBoundaryReason}");
        }

        // Ringing still blocks every Strike. Cacophony kills only after its draw counter expires.
        await InjectPowerAsync(state, player, new() { Target = "Player", PowerId = "CACOPHONY_POWER", Amount = 60 });
        var counter = player.Creature.GetPower<CacophonyPower>()!;
        var counted = TeamNativePotionBranch.Capture(state).EndRoundSuccessors(default).Single().Branch;
        if (!counted.Won) throw new InvalidOperationException("Pillage cut off the draw counter.");
        AssertCompletedDrawCount(counted.Simulator, 2 * counter.DynamicVars.Cards.IntValue);
        await PowerCmd.Remove(counter);

        // Gaining block is not itself an exit. Juggernaut converts it into real damage.
        await InjectRelicAsync(player, new() { RelicId = "THE_ABACUS" });
        var passive = TeamNativePotionBranch.Capture(state);
        using (SimulationNotificationIsolation.Enter())
        {
            var fork = passive.Simulator.Fork();
            fork.SimulateAutoPostPlay(player);
            if (fork.State.GetCreature(player.Creature).Block == 0 || PredictionCoverage.Collect(fork) is not
                [{ Key: "PILLAGE.OnPlay", Reason: nameof(PredictionRiskReason.UnresolvedCardDrawCycle), Compensated: false }])
                throw new InvalidOperationException("A passive shuffle listener hid the Pillage cycle.");
        }
        if (passive.EndRoundSuccessors(default).Any() || passive.Limits != TeamBoundaryKind.UnsupportedSemantic)
            throw new InvalidOperationException("An unresolved Pillage cycle became a settled turn.");
        await InjectPowerAsync(state, player, new() { Target = "Player", PowerId = "JUGGERNAUT_POWER", Amount = 20 });
        var reflected = TeamNativePotionBranch.Capture(state).EndRoundSuccessors(default).Single().Branch;
        if (!reflected.Won || reflected.Simulator.HasRisk)
            throw new InvalidOperationException("Pillage missed damage from repeated shuffles.");
        await PowerCmd.Remove(player.Creature.GetPower<JuggernautPower>()!);
        await RelicCmd.Remove(player.Relics.OfType<TheAbacus>().Single());

        // The native shuffle adds Soot, so the same blocked hand now has a finite exit.
        await InjectRelicAsync(player, new() { RelicId = ModelDb.Relic<BiiigHug>().Id.Entry, AddWithoutObtainedEffects = true });
        var next = TeamNativePotionBranch.Capture(state).EndRoundSuccessors(default).Single().Branch;
        if (next.Simulator.HasRisk || !next.Simulator.History.OfType<CombatPredictionCardDrawnEntry>().Any(d => d.Card.Id == "SOOT"))
            throw new InvalidOperationException("Pillage missed the shuffle relic.");
        var predicted = CaptureSimulated(next.Simulator, (SimulatedCombatState)next.Simulator.State.CombatState, player, enemy, false);
        int turn = player.PlayerCombatState!.TurnNumber;
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, turn));
        while (player.PlayerCombatState.TurnNumber <= turn || player.PlayerCombatState.Phase != PlayerTurnPhase.Play)
        { EnsureWithinDeadline(); await NextFrameAsync(); }
        AssertSnapshotEqual(predicted, CaptureActual(state, player, enemy, false), "SoloPillage", _request.ScenarioId);
        _completedChecks.Add("SoloPillage:blockedCyclesRejected:parentPreserved:damagingStrikes:infiniteCap:drawCounter:passiveBlock:shuffleDamage:shuffleRelicNative");
    }

    private const string SoloOpeningChoicesScenario = "TEAM-POTION-JOINT-ROUND-CHOICES-SOLO-1";

    private async Task AssertSoloOpeningChoicesAsync(CombatState state)
    {
        var player = state.Players.Single();
        var enemy = state.Enemies.Single();
        await ClearPlayerPilesAsync(player);
        // Foregone Conclusion parks before drawing. Zap channels an orb during
        // Mayhem, so the later Secret Weapon prompt cannot fork that history.
        await MegaCrit.Sts2.Core.Commands.OrbCmd.AddSlots(player, 1);
        await InjectPowerAsync(state, player, new() { Target = "Player", PowerId = "FOREGONE_CONCLUSION_POWER", Amount = 1 });
        await InjectPowerAsync(state, player, new() { Target = "Player", PowerId = "MAYHEM_POWER", Amount = 2 });
        await InjectCardAsync(state, player, new() { CardId = "DEFEND_IRONCLAD", Pile = "Draw", Count = 6 }, restoreSnapshot: true);
        foreach (var id in new[] { "ZAP", "SECRET_WEAPON", "BASH", "ANGER" })
            await InjectCardAsync(state, player, new() { CardId = id, Pile = "Draw", UpgradeLevels = id == "SECRET_WEAPON" ? 1 : 0 },
                restoreSnapshot: true);

        var live = ContinuationStamp.CaptureLive(state);
        var root = TeamNativePotionBranch.Capture(state);
        var parent = root.PlayDigest();
        var streams = root.RngPosition();
        var selected = root.EndRoundSuccessors(default).First(e => e.Branch.LastRoundChoices is
            [{ SourceId: "FOREGONE_CONCLUSION_POWER", Cards: [{ CardId: "DEFEND_IRONCLAD" }] },
             { SourceId: "MAYHEM_POWER", ContextId: "SECRET_WEAPON+1#1", Cards: [{ CardId: "BASH" }] }]);
        var tokens = selected.Choices!;
        var plans = selected.Branch.LastRoundChoices;
        var stats = new TeamActionCache(0) { PauseLog = [] };
        var replay = root.ForSearch(new(), stats).EndRoundSuccessors(default, tokens).Single().Branch;
        if (stats.Starts != 1 || stats.Resumes != 2 || stats.PauseLog is not [{ Point: TeamResumePoint.BeforeHand, Prefix: 0 }]
            || plans.Any(c => c.Timing != PlanChoiceTiming.PlayerTurnStart || c.Chooser != player.NetId)
            || replay.PlayDigest() != selected.Branch.PlayDigest() || !replay.RngPosition().SequenceEqual(selected.Branch.RngPosition()))
            throw new InvalidOperationException($"Solo opening replay: starts={stats.Starts}, resumes={stats.Resumes}, pauses={stats.PauseLog.Count}.");
        replay.Simulator.AssertForkable();
        if (root.EndRoundSuccessors(default, [tokens[0], tokens[1] + "x"]).Any()
            || root.EndRoundSuccessors(default, [tokens[1], tokens[0]]).Any()
            || root.EndRoundSuccessors(default, [tokens[0]]).Any()
            || root.PlayDigest() != parent || !root.RngPosition().SequenceEqual(streams) || ContinuationStamp.CaptureLive(state) != live)
            throw new InvalidOperationException("Solo opening accepted stale answers or modified its parent.");

        var predicted = CaptureSimulated(replay.Simulator, (SimulatedCombatState)replay.Simulator.State.CombatState, player, enemy, false);
        var selector = new PlannedCardSelector(plans);
        var manager = RunManager.Instance;
        using var scope = manager.CardSelectorStack.UseLocalSelector(selector);
        int turn = player.PlayerCombatState!.TurnNumber;
        manager.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, turn));
        while (player.PlayerCombatState.TurnNumber <= turn || player.PlayerCombatState.Phase != PlayerTurnPhase.Play)
        { EnsureWithinDeadline(); await NextFrameAsync(); }
        selector.AssertConsumed();
        AssertSnapshotEqual(predicted, CaptureActual(state, player, enemy, false), "SoloOpeningReplay", _request.ScenarioId);
        _completedChecks.Add("SoloOpening:beforeHand:mayhem:twoReplies:oneStart:parentPreserved:badTokensRejected:replayNative");
    }

    private async Task AssertSharedShuffleAfterTeamChoiceAsync(CombatState state, string mode)
    {
        var owner = state.Players[mode == "RNG" ? 0 : 1];
        bool transform = mode.Contains("GEN", StringComparison.Ordinal);
        bool multiple = mode.StartsWith("RNGPAIR", StringComparison.Ordinal) || mode.StartsWith("RNGTRIPLE", StringComparison.Ordinal) || mode == "RNGIMPLICIT";
        var owners = mode.StartsWith("RNGTRIPLE", StringComparison.Ordinal) ? state.Players.Skip(1).ToArray()
            : multiple ? new[] { owner, state.Players[2] } : [owner];
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!saves.SeenFtue("shuffle_ftue")) saves.MarkFtueAsComplete("shuffle_ftue");
        foreach (var member in state.Players)
        {
            await ClearPlayerPilesAsync(member);
            if (owners.Contains(member))
            {
                await InjectPowerAsync(state, member, new() { Target = "Player", PowerId = transform ? "ENTROPY_POWER" : "TYRANNY_POWER", Amount = mode == "RNGIMPLICIT" ? 20 : 1 });
                if (!transform) await InjectPowerAsync(state, member, new() { Target = "Player", PowerId = "DARK_EMBRACE_POWER" });
                foreach (string id in new[] { "STRIKE_IRONCLAD", "DEFEND_IRONCLAD" })
                    await InjectCardAsync(state, member, new() { CardId = id, Pile = "Draw", Count = 3 });
            }
            foreach (string id in new[] { "STRIKE_IRONCLAD", "DEFEND_IRONCLAD", "BASH", "POMMEL_STRIKE",
                         "HEADBUTT", "SHRUG_IT_OFF", "STRIKE_SILENT" })
                await InjectCardAsync(state, member, new() { CardId = id, Pile = "Discard" });
        }
        var root = TeamDecisionRoot.Capture(state);
        var branch = root.NativeRoot ?? throw new InvalidOperationException(root.Boundary);
        var enemy = state.Enemies.Single();
        MoveStateSnapshot[] Snapshot(TeamNativePotionBranch b) => state.Players.Select(p =>
            CaptureSimulated(b.Simulator, (SimulatedCombatState)b.Simulator.State.CombatState, p, enemy, false)).ToArray();
        var parent = Snapshot(branch);
        using var it = branch.EndRoundSuccessors(default).GetEnumerator();
        var order = mode.EndsWith("BACK", StringComparison.Ordinal) ? owners.Reverse().ToArray() : owners;
        if (mode == "RNGIMPLICIT")
        {
            if (it.MoveNext() || branch.Limits != TeamBoundaryKind.InterleavingConflict || branch.RoundBoundaryReason?.Contains("并发隐式选牌", StringComparison.Ordinal) != true)
                throw new InvalidOperationException($"Forced simultaneous choices must identify the boundary: {branch.RoundBoundaryReason}");
            _completedChecks.Add("TeamSharedShuffle:implicitOrderExplicitBoundary");
            return;
        }
        if (multiple)
        {
            bool found = false;
            while (it.MoveNext())
            {
                var answers = it.Current.Branch.LastRoundChoices;
                if (answers.Select(c => c.Chooser).SequenceEqual(order.Select(p => (ulong?)p.NetId))
                    && answers.All(c => c.Cards.Count == 1 && c.Cards[0].CardId == "STRIKE_IRONCLAD"))
                { found = true; break; }
            }
            if (!found)
                throw new InvalidOperationException($"Missing explicit response order: {branch.RoundBoundaryReason}");
        }
        else if (!it.MoveNext()) throw new InvalidOperationException($"Shared shuffle blocked: {branch.RoundBoundaryReason}");
        var selected = it.Current;
        var predicted = Snapshot(selected.Branch);
        if (!it.MoveNext()) throw new InvalidOperationException("No alternative exhaust candidate");

        var after = Snapshot(selected.Branch);
        var parentAfter = Snapshot(branch);
        for (int i = 0; i < predicted.Length; i++)
        {
            AssertSnapshotEqual(parent[i], parentAfter[i], "TeamSharedShuffleRoot", $"P{i+1}");
            AssertSnapshotEqual(predicted[i], after[i], "TeamSharedShuffleSibling", $"P{i+1}");
        }
        var actions = branch.EndingPlayers().Select(id => new TeamAction(id, "End", "", null)).ToArray();
        actions[^1] = actions[^1] with { Choices = selected.Choices };
        if (!TeamPotionSearch.TryReplay(root, actions, out _)) throw new InvalidOperationException("Cannot replay selected team exhaust.");
        if (multiple)
        {
            var sampledOwners = new HashSet<ulong?>();
            for (int seed = 0; seed < 32 && sampledOwners.Count < order.Length; seed++)
                sampledOwners.Add(branch.SampleEndRound(default, new Random(seed)).First().Branch.LastRoundChoices[0].Chooser);
            if (sampledOwners.Count != order.Length)
                throw new InvalidOperationException("Bounded rollouts did not explore every first responder.");
        }
        var manager = RunManager.Instance;
        var selector = new PlannedCardSelector(selected.Branch.LastRoundChoices);
        // UseLocalSelector keeps the native hook action and its pause before selection.
        // PushSelector(player, ...) would bypass SignalPlayerChoiceBegun completely.
        if (mode == "RNG")
        {
            using var scope = manager.CardSelectorStack.UseLocalSelector(selector);
            int turn = owner.PlayerCombatState!.TurnNumber;
            foreach (var member in state.Players) manager.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(member, turn));
            while (state.Players.Any(p => p.PlayerCombatState!.TurnNumber <= turn || p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
            { EnsureWithinDeadline(); await NextFrameAsync(); }
        }
        else await FinishWithRemoteTeamChoicesAsync(state, order, selector);
        selector.AssertConsumed();
        for (int i = 0; i < predicted.Length; i++)
            AssertSnapshotEqual(predicted[i], CaptureActual(state, state.Players[i], enemy, false), "TeamSharedShuffleNative", $"P{i+1}");
        foreach (var p in owners)
            _completedChecks.Add($"NativeResponse:P{state.Players.ToList().IndexOf(p)+1}:" +
                string.Join(",", (transform ? p.PlayerCombatState!.Hand : p.PlayerCombatState!.DrawPile).Cards.Select(c => c.Id.Entry)));
        _completedChecks.Add($"{(transform ? "Entropy:CombatCardGeneration" : "TyrannyDarkEmbrace:Shuffle")}:{state.Players.Count}seats:nativePause:forkReplay");
    }

    private async Task FinishWithRemoteTeamChoicesAsync(CombatState state, IReadOnlyList<Player> responseOrder, PlannedCardSelector? selector,
        Func<Player,Task<IReadOnlyList<CardModel>>>? chooseNative = null)
    {
        var manager = RunManager.Instance;
        // The single-process game's choice synchronizer rejects remote seats. Feed the
        // game's replay transport into that one service; hook/action scheduling stays native.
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
            while (responseOrder.Any(p => sync.ChoiceIds.ElementAtOrDefault(state.Players.ToList().IndexOf(p)) <= ids[p]))
            { EnsureWithinDeadline(); await NextFrameAsync(); }
            for (int index=0;index<responseOrder.Count;index++)
            {
                var p=responseOrder[index];
                var hand = p.PlayerCombatState!.Hand.Cards;
                var selected = chooseNative != null ? await chooseNative(p) : selector == null ? [hand[0]] : (await selector.GetSelectedCards(hand, 1, 1)).ToArray();
                sync.ReceiveReplayChoice(p, ids[p]++, PlayerChoiceResult.FromMutableCombatCards(selected).ToNetData());
                if (responseOrder.Skip(index+1).Contains(p))
                {
                    int slot = state.Players.ToList().IndexOf(p);
                    while (sync.ChoiceIds.ElementAtOrDefault(slot) <= ids[p])
                    { EnsureWithinDeadline(); await NextFrameAsync(); }
                }
                else while (p.PlayerCombatState.Phase != PlayerTurnPhase.Play)
                { EnsureWithinDeadline(); await NextFrameAsync(); }
            }
            while (state.Players.Any(p => p.PlayerCombatState!.TurnNumber <= turn || p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
            { EnsureWithinDeadline(); await NextFrameAsync(); }
        }
        finally { TestFlags.ShouldSendResumeForRemotePlayers = previous; service.SetValue(manager, original); }
    }

    private async Task AssertTeamAutoEndAsync(CombatState state)
    {
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!saves.SeenFtue("shuffle_ftue")) saves.MarkFtueAsComplete("shuffle_ftue");
        var members = state.Players;
        foreach (var member in members)
        {
            await InjectCardAsync(state, member, new() { CardId = "VOID_FORM" });
            SetEnergy(member, 8);
        }
        var root = TeamDecisionRoot.Capture(state);
        var branch = root.NativeRoot ?? throw new InvalidOperationException(root.Boundary);
        var actions = new List<TeamAction>();
        TeamNativePotionBranch? firstCaster = null;
        foreach (var p in members)
        {
            var step = branch.Successors(default, actorFilter: p.NetId).Single(s => s.Action.ItemId == "VOID_FORM");
            actions.Add(step.Action);
            if (actions.Count == 1 && (step.Branch.LastActionAdvancedPhase ||
                step.Branch.EndingPlayers().Contains(p.NetId) || !step.Branch.EndingPlayers().Contains(members[1].NetId)))
                throw new InvalidOperationException("Void Form must lock only its caster while another player can act.");
            branch = step.Branch;
            firstCaster ??= branch;
        }
        if (!branch.LastActionAdvancedPhase || !TeamPotionSearch.TryReplay(root, actions, out _))
            throw new InvalidOperationException("The final auto-end card must cross the turn boundary and replay without an explicit end.");
        branch = firstCaster!.EndRound() ?? throw new InvalidOperationException(firstCaster.RoundBoundaryReason);
        var enemy = state.Enemies.Single();
        var shadow = (SimulatedCombatState)branch.Simulator.State.CombatState;
        var predicted = members.Select(p => CaptureSimulated(branch.Simulator, shadow, p, enemy, false)).ToArray();
        int turn = members[0].PlayerCombatState!.TurnNumber;
        var caster = members[0];
        var card = caster.PlayerCombatState!.Hand.Cards.Single(c => c.Id.Entry == "VOID_FORM");
        if (!await PlayNativeCardAsync(card, null)) throw new InvalidOperationException("Native Void Form was not playable.");
        while (!CombatManager.Instance.IsPlayerReadyToEndTurn(caster)) { EnsureWithinDeadline(); await NextFrameAsync(); }
        RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(members[1], turn));
        while (members.Any(p => p.PlayerCombatState!.TurnNumber <= turn || p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
        { EnsureWithinDeadline(); await NextFrameAsync(); }
        for (int i = 0; i < members.Count; i++)
            AssertSnapshotEqual(predicted[i], CaptureActual(state, members[i], enemy, false), "TeamAutoEnd", $"P{i + 1}");
        _completedChecks.Add("TeamAutoEnd:twoVoidForms:onlyCasterLocked:noSpuriousEnd:nativeNextRound");

        // P2 answers Tyranny, then Mayhem auto-plays Void Form in the same
        // resumed setup. P1 must still be allowed to act in the new round.
        var responder = members[1];
        await ClearPlayerPilesAsync(responder);
        // Tyranny draws one additional card. Leave the seventh for Mayhem.
        foreach (var id in new[] { "STRIKE_IRONCLAD", "DEFEND_IRONCLAD", "BASH", "ANGER", "HEADBUTT", "DEFEND_SILENT", "VOID_FORM" })
            await InjectCardAsync(state, responder, new() { CardId = id, Pile = "Draw" }, restoreSnapshot: true);
        foreach (var id in new[] { "TYRANNY_POWER", "MAYHEM_POWER" })
            await InjectPowerAsync(state, responder, new() { Target = "Player", PowerId = id, Amount = 1 });
        var opening = TeamNativePotionBranch.Capture(state);
        var resumed = opening.EndRoundSuccessors(default).First();
        var replay = opening.EndRoundSuccessors(default, resumed.Choices).Single().Branch;
        foreach (var settled in new[] { resumed.Branch, replay })
        {
            if (settled.LastRoundChoices.Single().SourceId != "TYRANNY_POWER" ||
                !settled.WasReady(responder.NetId) || !settled.EndingPlayers().SequenceEqual([caster.NetId]) ||
                !settled.RngPosition().SequenceEqual(resumed.Branch.RngPosition()))
                throw new InvalidOperationException($"Resumed opening: ready={settled.WasReady(responder.NetId)} " +
                    $"active={string.Join(',', settled.EndingPlayers())} choices={settled.LastRoundChoices.Single().SourceId} " +
                    $"draw={string.Join(',', responder.PlayerCombatState!.DrawPile.Cards.Select(c => c.Id.Entry))} " +
                    $"hand={string.Join(',', settled.Hand(responder.NetId).Select(c => c.Preview.Id.Entry))}.");
            settled.Simulator.AssertForkable();
        }
        _completedChecks.Add("TeamAutoEnd:resumedTyranny:mayhemVoidForm:onlyCasterLocked:replayed");
    }

    private async Task AssertTeamEnemyChoicesAsync(CombatState state)
    {
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!saves.SeenFtue("shuffle_ftue")) saves.MarkFtueAsComplete("shuffle_ftue");
        var enemy = state.Enemies.Single();
        ConfigureMonsterMove(enemy, new() { MonsterId = "KnowledgeDemon", MoveId = "CURSE_OF_KNOWLEDGE_MOVE" });
        var root = TeamDecisionRoot.Capture(state);
        var branch = root.NativeRoot ?? throw new InvalidOperationException(root.Boundary);
        var members = state.Players.ToArray();
        var paths = branch.EndRoundSuccessors(default).ToArray();
        string[] ids = members.Select((_, i) => i % 2 == 0 ? "MIND_ROT" : "DISINTEGRATION").ToArray();
        if (paths.Length != 1 << members.Length) throw new InvalidOperationException($"Expected {1 << members.Length} independent choices, got {paths.Length}: {branch.RoundBoundaryReason}");
        var path = paths.Single(p => p.Choices?.Length == members.Length && ids.Select((id, index) =>
            p.Choices[index].StartsWith($"@{members[index].NetId}:{id}+", StringComparison.Ordinal)).All(match => match));
        var actions = branch.EndingPlayers().Select(id => new TeamAction(id, "End", "", null)).ToArray();
        actions[^1] = actions[^1] with { Choices = path.Choices };
        var plans = new TeamChoiceTokens(root.Fingerprint);
        if (!TeamPotionSearch.TryReplayDetailed(root, actions, out var membersAfter, out bool won, out _, plans: plans))
            throw new InvalidOperationException("Round choices failed replay.");
        var route = new TeamSearchResult(actions, membersAfter, null, false, won, 0) { PreparedChoices = plans };
        if (TeamChoiceTokens.Head(root, route) is not { } prepared ||
            !prepared.Select(p => p.Chooser).SequenceEqual(members.Select(m => (ulong?)m.NetId)) ||
            TeamChoiceTokens.Head(root, route with { Actions = [.. actions] }) != null ||
            TeamChoiceTokens.Head(root with { Fingerprint = "stale" }, route) != null ||
            TeamChoiceTokens.Head(root, route with { PreparedChoices = null }) != null)
            throw new InvalidOperationException("Native choice plans lost their chooser, route or root binding.");
        actions[^1] = actions[^1] with { Choices = path.Choices!.Reverse().ToArray() };
        if (TeamPotionSearch.TryReplayDetailed(root, actions, out _, out _, out _)) throw new InvalidOperationException("Seat-swapped choices accepted.");
        var shadow = (SimulatedCombatState)path.Branch.Simulator.State.CombatState;
        var predicted = members.Select(p => CaptureSimulated(path.Branch.Simulator, shadow, p, enemy, false)).ToArray();
        var manager = RunManager.Instance;
        var selectors = ids.Select(id => new PlannedCardSelector(new PlanCardChoice(PlanChoiceEffect.ApplyKnowledgeCurse,
            PileType.None, [new(id, 0, string.Empty, 0, 0, id)]))).ToArray();
        using var scopes = new NativeTeamChoiceScope(members.Select((p, index) => manager.CardSelectorStack.PushSelector(p, selectors[index])).ToArray());
        int turn = members[0].PlayerCombatState!.TurnNumber;
        foreach (var member in members) manager.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(member, turn));
        while (members.Any(p => p.PlayerCombatState!.TurnNumber <= turn || p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
        { EnsureWithinDeadline(); await NextFrameAsync(); }
        for (int i = 0; i < members.Length; i++)
        {
            selectors[i].AssertConsumed();
            AssertSnapshotEqual(predicted[i], CaptureActual(state, members[i], enemy, false), "TeamEnemyChoice", ids[i]);
        }
        _completedChecks.Add($"TeamEnemyChoices:{paths.Length}combinations:{members.Length}seatReplay:rejectSwapped:allNativeSnapshots");
    }

    private sealed class NativeTeamChoiceScope(IDisposable[] scopes) : IDisposable
    {
        public void Dispose()
        {
            for (int i = scopes.Length - 1; i >= 0; i--) scopes[i].Dispose();
        }
    }
}
