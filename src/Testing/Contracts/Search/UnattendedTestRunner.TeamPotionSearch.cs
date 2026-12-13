using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private void AssertTeamStrengthOrdering(CombatState state)
    {
        var holder = state.Players[0];
        var attacker = state.Players[1];
        InjectPotionForTest(holder, "FLEX_POTION");
        InjectPotionForTest(holder, "STRENGTH_POTION");
        var root = TeamDecisionRoot.Capture(state);
        using var isolation = SimulationNotificationIsolation.Enter();
        var parent = root.NativeRoot!.Successors(default, actorFilter: holder.NetId)
            .Single(edge => edge.Action.ItemId == "BASH").Branch;
        var firstHand = parent.Simulator.State.GetPlayerCombatState(holder).Hand.Cards;
        var secondHand = parent.Simulator.State.GetPlayerCombatState(attacker).Hand.Cards;
        if (firstHand.Count != 0 || secondHand.Count != 1 || secondHand[0].Preview.Id.Entry != "STRIKE_IRONCLAD")
            throw new InvalidOperationException("Strength ordering requires an empty hand and a playable Strike.");
        var policy = new TeamRolloutPolicy();
        var edges = parent.Successors(default, actorFilter: holder.NetId).ToArray();
        double Score(string item, Player target)
        {
            var (action, branch) = edges.Single(edge => edge.Action.ItemId == item && edge.Action.TargetId == target.Creature.CombatId);
            return policy.Score(parent, branch, [action], 0, 0);
        }
        double empty = Score("FLEX_POTION", holder), playable = Score("FLEX_POTION", attacker);
        double permanent = Score("STRENGTH_POTION", holder);
        if (empty != 0 || playable <= empty || permanent <= 0 || permanent != Score("STRENGTH_POTION", attacker))
            throw new InvalidOperationException($"Temporary strength (empty/Strike)={empty}/{playable}, permanent={permanent}.");
        if (root.Fingerprint != TeamDecisionRoot.Capture(state).Fingerprint)
            throw new InvalidOperationException("Potion ordering changed the live root.");
        _completedChecks.Add($"TeamStrengthOrder:temporary={empty}/{playable}:permanent={permanent}:rootPreserved");
    }

    private async Task AssertTeamCoverDeathAsync(CombatState state)
    {
        var protector = state.Players[0];
        var recipient = state.Players[1];
        protector.Creature.SetCurrentHpInternal(1);
        await PowerCmd.Apply<CoveredPower>(new ThrowingPlayerChoiceContext(), recipient.Creature,
            1m, protector.Creature, null);
        var foul = InjectPotionForTest(recipient, "FOUL_POTION");
        var root = TeamDecisionRoot.Capture(state).NativeRoot ?? throw new InvalidOperationException("Missing team root");
        var enemy = state.Enemies.Single();
        MoveStateSnapshot[] expected;
        using (SimulationNotificationIsolation.Enter())
        {
            var next = root.Successors(default, actorFilter: recipient.NetId)
                .SingleOrDefault(pair => pair.Action.ItemId == "FOUL_POTION").Branch ??
                throw new InvalidOperationException("Protector death was rejected by the team simulator.");
            var combat = (SimulatedCombatState)next.Simulator.State.CombatState;
            if (next.Members().Single(m => m.PlayerId == protector.NetId).HpAfter != 0 ||
                combat.GetAmount<CoveredPower>(recipient.Creature) != 0 ||
                ((SimulatedCombatState)root.Simulator.State.CombatState).GetAmount<CoveredPower>(recipient.Creature) != 1)
                throw new InvalidOperationException("Covered did not expire on the protector's death in the child only.");
            expected = state.Players.Select(p => CaptureSimulated(next.Simulator, combat, p, enemy, false)).ToArray();
        }
        foul.EnqueueManualUse(null);
        while (protector.Creature.IsAlive || recipient.PotionSlots.Contains(foul) ||
            RunManager.Instance.ActionExecutor.IsRunning || !RunManager.Instance.ActionQueueSet.IsEmpty)
        {
            EnsureWithinDeadline();
            await NextFrameAsync();
        }
        for (int i = 0; i < state.Players.Count; i++)
            AssertSnapshotEqual(expected[i], CaptureActual(state, state.Players[i], enemy, false), "TeamCoverDeath", $"P{i+1}");
        _completedChecks.Add("TeamCoverDeath:ProtectorDown:RecipientAlive:CoverageRemoved:ParentUnchanged");
    }

    private async Task AssertTeamPotionSearchAsync(CombatState state)
    {
        if (_request.ScenarioId == "TEAM-POTION-JOINT-TACTICS")
        {
            await AssertTeamTacticsAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-LANES")
        {
            await AssertTeamLanesAsync(state);
            return;
        }
        if (_request.ScenarioId.StartsWith("TEAM-POTION-JOINT-PAUSE-", StringComparison.Ordinal))
        {
            await AssertTeamPauseAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-CONSERVATION")
        {
            await AssertTeamPotionConservationAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-WORKER-PROOF-4")
        {
            await AssertTeamEndgameAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-AUTOMATION-INBOX")
        {
            await AssertTeamAutomationInboxAsync(state);
            return;
        }
        if (_request.ScenarioId.StartsWith("TEAM-POTION-JOINT-CONTINUATION", StringComparison.Ordinal))
        {
            await AssertTeamContinuationAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-STRENGTH-ORDER")
        {
            AssertTeamStrengthOrdering(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-COVER-DEATH")
        {
            await AssertTeamCoverDeathAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-KNIGHT-HEX")
        {
            await AssertTeamKnightHexAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-QUEEN-DOMINION")
        {
            await AssertTeamQueenDominionAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-DOWNED-COMPOST")
        {
            await AssertTeamDownedCompostAsync(state);
            return;
        }
        if (_request.ScenarioId.StartsWith("TEAM-POTION-JOINT-ROUND-CHOICES-", StringComparison.Ordinal))
        {
            await AssertTeamRoundChoicesAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-FORMS")
        {
            await AssertTeamBossFormsAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-STEAM")
        {
            await AssertTeamSteamAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-SANDPIT")
        {
            await AssertTeamSandpitAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-ILLUSION")
        {
            await AssertTeamIllusionAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-SUPPORT")
        {
            await AssertTeamSupportEffectsAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-ARROWS")
        {
            await AssertTeamArrowsAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-AUTO-END")
        {
            await AssertTeamAutoEndAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-WORKER")
        {
            await AssertTeamWorkerAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-ENEMY-CHOICES")
        {
            await AssertTeamEnemyChoicesAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-CHOICE-CACHE")
        {
            await AssertTeamChoiceCacheAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-WORKER-DIRECTIVES")
        {
            await AssertTeamWorkerPotionsAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-DIRECTIVES")
        {
            await AssertTeamPotionDirectivesAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-REFINEMENT")
        {
            await AssertTeamRefinementAsync(state);
            return;
        }
        if (_request.ScenarioId == "TEAM-POTION-JOINT-MULTIROUND")
        {
            await AssertTeamMultiroundAsync(state);
            return;
        }
        var first = state.Players[0];
        var ally = state.Players[1];
        if (_request.ScenarioId == "TEAM-POTION-JOINT-FOUL")
        {
            first.Creature.SetCurrentHpInternal(1);
            InjectPotionForTest(first, "FIRE_POTION");
            var foul = InjectPotionForTest(ally, "FOUL_POTION");
            InjectPotionForTest(ally, "BLOCK_POTION");
            var captured = TeamDecisionRoot.Capture(state);
            var initial = captured.NativeRoot ?? throw new InvalidOperationException("Missing native potion root");
            using (SimulationNotificationIsolation.Enter())
            {
                var used = initial.Successors(default).Single(pair => pair.Action.ItemId == "FOUL_POTION");
                if (used.Branch.Members().Single(p => p.PlayerId == first.NetId).HpAfter != 0)
                    throw new InvalidOperationException("Foul Potion did not kill the 1 HP potion holder.");
                var next = used.Branch.Successors(default).Select(pair => pair.Action).ToArray();
                if (next.Any(a => a.ActorId == first.NetId || a.Kind == "Potion" && a.TargetId == first.Creature.CombatId)
                    || !next.Any(a => a.ItemId == "BLOCK_POTION" && a.TargetId == ally.Creature.CombatId))
                    throw new InvalidOperationException("A dead holder/recipient was accepted, or the surviving holder was excluded.");
                foreach (var invalid in new[] {
                    new TeamAction(first.NetId, "Potion", "FIRE_POTION", state.Enemies.Single().CombatId, 0),
                    new TeamAction(ally.NetId, "Potion", "BLOCK_POTION", first.Creature.CombatId, 1) })
                    if (TeamPotionSearch.TryReplay(captured, [used.Action, invalid], out _))
                        throw new InvalidOperationException("Peer advice accepted post-death potion use.");
            }
            foul.EnqueueManualUse(null);
            while (first.Creature.IsAlive || ally.PotionSlots.Contains(foul)) { EnsureWithinDeadline(); await NextFrameAsync(); }
            _completedChecks.Add("TeamPotion:NativeFoulKillsHolder:NoPostDeathUseOrTarget:SurvivorCanDrink");
            return;
        }

        bool strength = _request.ScenarioId == "TEAM-POTION-JOINT-STRENGTH";
        bool extra = _request.ScenarioId == "TEAM-POTION-JOINT-AMBERGRIS";
        if (extra) { state.Enemies.Single().SetCurrentHpInternal(26); InjectPotionForTest(first, "AMBERGRIS"); }
        else if (strength) { state.Enemies.Single().SetCurrentHpInternal(20); InjectPotionForTest(first, "STRENGTH_POTION"); }
        else { ally.Creature.SetCurrentHpInternal(1); InjectPotionForTest(ally, "FAIRY_IN_A_BOTTLE"); }
        var root = TeamDecisionRoot.Capture(state);
        if (!root.UsesNativePotions) throw new InvalidOperationException("Unexpected scalar search.");
        var full = await Task.Run(() => TeamAdviceSearch.SearchAdaptive(root, 3000, TimeSpan.FromSeconds(10), default, null, seed: 11));
        AssertTeamReplay(root, full);
        var plan = TeamOpeningOracle(root);
        if (!TeamPotionSearch.TryReplay(root, plan.Actions, out var replay)
            || !replay.All(r => plan.Members.Any(m => m.PlayerId == r.PlayerId && m.HpAfter == r.HpAfter
                     && m.HpLost == r.HpLost && m.PotionsUsed.SequenceEqual(r.PotionsUsed))))
            throw new InvalidOperationException($"Failed to replay selected team route: {plan.Boundary}");
        if (extra)
        {
            var potion = plan.Actions.SingleOrDefault(a => a.ItemId == "AMBERGRIS");
            var extraActor = state.Players.SingleOrDefault(p => p.Creature.CombatId == potion?.TargetId);
            var following = plan.Actions.SkipWhile(a => a.Kind != "End").SkipWhile(a => a.Kind == "End").ToArray();
            if (!plan.Won || following.Length == 0 || following.Any(a => a.ActorId != extraActor?.NetId))
                throw new InvalidOperationException($"Ambergris did not produce an extra-turn lethal: {plan.Boundary}, " +
                    string.Join(" ", plan.Actions.Select(a => a.ItemId + "/" + a.Kind)));
            // Fake multiplayer auto-readies the excluded seat. Replay with the real ENet driver for native parity.
            _completedChecks.Add($"TeamPotion:AmbergrisSearchAndReplay:steps={plan.Transitions}");
            return;
        }
        else if (strength)
        {
            if (!plan.Won || plan.Actions.SingleOrDefault(a => a.Kind == "Potion") is not { } action ||
                action.ActorId != first.NetId || action.TargetId != ally.Creature.CombatId)
                throw new InvalidOperationException("Expected ally strength to turn Bash + Strike into 20 damage.");
        }
        else if (plan.Actions.Any(a => a.ItemId == "FAIRY_IN_A_BOTTLE")
            || !plan.Members.Single(m => m.PlayerId == ally.NetId).PotionsUsed.Contains("FAIRY_IN_A_BOTTLE"))
            throw new InvalidOperationException("Fairy must be consumed automatically by its holder.");
        await PlayTeamPotionPlanAsync(state, plan.Actions);
        if (!strength)
        {
            var elapsed = Stopwatch.StartNew();
            while (ally.PotionSlots.Any(slot => slot != null) || ally.Creature.CurrentHp <= 1 || first.Creature.CurrentHp >= first.Creature.MaxHp)
            {
                EnsureWithinDeadline();
                if (elapsed.Elapsed > TimeSpan.FromSeconds(12))
                    throw new InvalidOperationException($"Fairy native settlement: hp={first.Creature.CurrentHp}/{ally.Creature.CurrentHp}; " +
                        $"phase={first.PlayerCombatState?.Phase}/{ally.PlayerCombatState?.Phase}; pending={ally.PotionSlots.Any(s => s != null)}.");
                await NextFrameAsync();
            }
        }
        if (strength != state.Enemies.All(e => !e.IsAlive)
            || plan.Members.Any(m => state.Players.Single(p => p.NetId == m.PlayerId).Creature.CurrentHp != m.HpAfter)
            || state.Players.Any(p => p.PotionSlots.Any(slot => slot != null)))
            throw new InvalidOperationException("Replayed HP or inventory differs from native combat.");
        _completedChecks.Add($"TeamPotion:Native{(strength ? "AllyStrengthLethal" : "AutomaticFairy")}:Replay:steps={plan.Transitions}");
    }

    private async Task PlayTeamPotionPlanAsync(CombatState state, TeamAction[] actions)
    {
        foreach (var action in actions)
        {
            var actor = state.Players.Single(p => p.NetId == action.ActorId);
            var target = action.TargetId is { } id ? state.Creatures.Single(c => c.CombatId == id) : null;
            if (action.Kind == "Potion")
            {
                var potion = actor.GetPotionAtSlotIndex(action.Slot!.Value)!;
                potion.EnqueueManualUse(target);
                while (actor.PotionSlots.Contains(potion)) { EnsureWithinDeadline(); await NextFrameAsync(); }
                await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
            }
            else if (action.Kind == "Card")
            {
                var card = actor.PlayerCombatState!.Hand.Cards.First(c => c.Id.Entry == action.ItemId);
                var play = new PlayCardAction(card, target);
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(play);
                await play.CompletionTask;
            }
            else
            {
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(actor, actor.PlayerCombatState!.TurnNumber));
            }
        }
    }

    private async Task AssertTeamPotionDirectivesAsync(CombatState state)
    {
        var first = state.Players[0];
        var second = state.Players[1];
        const string id = "BLOCK_POTION";
        var firstBottle = InjectPotionForTest(first, id);
        var secondBottle = InjectPotionForTest(second, id);
        state.Enemies.Single().SetCurrentHpInternal(6);
        var root = TeamDecisionRoot.Capture(state);
        var protect = new TeamPotionDirective(first.NetId, 0, id, SolverPotionDirective.Disabled);
        var force = new TeamPotionDirective(second.NetId, 0, id, SolverPotionDirective.Force);

        Task<TeamSearchResult> Solve(TeamPotionDirective[] rules, TeamAction[]? previous = null) =>
            Task.Run(() => TeamAdviceSearch.SearchConfigured(root, 400, TimeSpan.FromSeconds(6),
                default, null, 31, TeamSearchOptions.Default with { PotionDirectives = rules }, previous, 16));

        var unfiltered = await Solve([]);
        var smart = await Solve([protect with { Directive = SolverPotionDirective.Smart }]);
        if (!unfiltered.Won || unfiltered.Actions.Any(a => a.Kind == "Potion") ||
            !unfiltered.Actions.SequenceEqual(smart.Actions) || unfiltered.Transitions != smart.Transitions)
            throw new InvalidOperationException("Smart changed the unconstrained search's lethal route or traversal.");

        var useSecond = await Solve([protect, force], unfiltered.Actions);
        var swap = new[] { force with { ActorId = first.NetId }, protect with { ActorId = second.NetId } };
        var useFirst = await Solve(swap, useSecond.Actions);
        foreach (var (plan, owner) in new[] { (useSecond, second), (useFirst, first) })
        {
            AssertTeamReplay(root, plan);
            if (!plan.Won || !plan.Complete || plan.RestoredSteps != 0 ||
                plan.Actions.Where(a => a.Kind == "Potion").SingleOrDefault() is not { } potion ||
                potion.ActorId != owner.NetId || potion.Slot != 0 || potion.ItemId != id)
                throw new InvalidOperationException("An invalid incumbent or the wrong seat's bottle was accepted.");
        }
        var restored = await Solve(swap, useFirst.Actions);
        if (!restored.Won || restored.RestoredSteps == 0)
            throw new InvalidOperationException("Compatible forced-potion win did not survive a warm restart.");

        await PlayTeamPotionPlanAsync(state, useFirst.Actions);
        if (state.Enemies.Any(e => e.IsAlive) || first.PotionSlots.Contains(firstBottle) ||
            !second.PotionSlots.Contains(secondBottle) || useFirst.Members.Any(m =>
                state.Players.Single(p => p.NetId == m.PlayerId).Creature.CurrentHp != m.HpAfter))
            throw new InvalidOperationException("Native terminal or surviving potion inventories disagree.");
        _completedChecks.Add($"TeamPotionPolicy:sameSlotSameId:swappedOwners:incompatibleWarmRejected:" +
            $"compatibleWarm={restored.RestoredSteps}:unfiltered={unfiltered.Transitions}:nativeProtectedSlotIntact");
    }

    private async Task AssertTeamWorkerPotionsAsync(CombatState state)
    {
        var first = state.Players[0];
        var second = state.Players[1];
        var root = TeamDecisionRoot.Capture(state);
        var archive = TeamWorkerPortfolio.Capture(state, root) ??
            throw new InvalidOperationException("Team worker requires a captured replay.");
        const string id = "BLOCK_POTION";
        var protect = new TeamPotionDirective(first.NetId, 0, id, SolverPotionDirective.Disabled);
        var options = TeamSearchOptions.Default with { PotionDirectives =
            [protect, protect with { ActorId = second.NetId }] };
        var retained = await Task.Run(() => TeamAdviceSearch.SearchConfigured(root, 4000, TimeSpan.FromSeconds(8),
            default, null, 37, options, null, 16));
        if (!retained.Won || retained.Actions.Any(a => a.Kind == "Potion"))
            throw new InvalidOperationException("Expected an all-protected team win.");
        var force = new TeamPotionDirective(second.NetId, 0, id, SolverPotionDirective.Force);
        options = options with { PotionDirectives = [protect, force] };
        var request = archive with { Options = options, Incumbent = retained.Actions };
        TeamSearchResult? best = null;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var usage = await TeamWorkerPortfolio.RunAsync(request, 1, 4000, TimeSpan.FromSeconds(45), 53,
            candidate =>
            {
                if (!TeamPotionPolicy.AllowsResult(options.PotionDirectives, candidate.Actions, candidate.Terminal))
                    throw new InvalidOperationException("Team worker published a route outside the host's potion policy.");
                AssertTeamReplay(root, candidate);
                if (best == null || TeamAdviceSearch.Compare(candidate, best) <= 0) best = candidate;
            }, stop.Token);
        if (usage.Started != 1 || usage.UnreportedQuota != 0 || best is not { Won: true, RestoredSteps: 0 } ||
            !best.Actions.Any(a => a.Kind == "Potion" && force.Matches(a.ActorId, a.Slot, a.ItemId)))
            throw new InvalidOperationException($"Worker failed to enforce the live host's potion choices: {usage}, best={best?.Won}.");
        var kept = await TeamWorkerPortfolio.VerifyAsync(archive, retained.Actions, stop.Token, TimeSpan.FromSeconds(12));
        var spent = await TeamWorkerPortfolio.VerifyAsync(archive, best.Actions, stop.Token, TimeSpan.FromSeconds(12));
        if (kept == null || spent == null || kept.Id == spent.Id || kept.Root != root.Fingerprint || spent.Root != root.Fingerprint ||
            kept.Seats.Single(p => p.Player == second.NetId).Potions[0] != id ||
            spent.Seats.Single(p => p.Player == second.NetId).Potions[0] != null ||
            spent.Seats.Single(p => p.Player == first.NetId).Potions[0] != id)
            throw new InvalidOperationException($"Expected two distinct native victory exits on the same root: kept={kept != null}, spent={spent != null}.");
        _completedChecks.Add("TeamNativeProof:originalRoot:twoNativeVictoryReceipts:keptOrSpentSeat2:serializedExits");
        _completedChecks.Add($"TeamWorkerPotionPolicy:incompatibleIncumbentRejected:seat2Forced:seat1Protected:work={usage.Transitions}");
    }
}
