using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertSoloSandpitAsync(CombatState state)
    {
        var boss = state.Enemies.Single();
        var player = state.Players.Single().Creature;
        var pit = (SandpitPower)ModelDb.Power<SandpitPower>().ToMutable();
        pit.Target = player;
        await PowerCmd.Apply(new ThrowingPlayerChoiceContext(), pit, boss, 1, boss, null);
        player.SetCurrentHpInternal(17);
        await SetBlockAsync(player, 99);
        using var ledger = new CombatReplayOutcome(state);
        var end = ReplaySoloBossEnd(state);
        try
        {
            await CreatureCmd.Damage(new ThrowingPlayerChoiceContext(), player, 3, ValueProp.Unblockable | ValueProp.Unpowered, boss);
            await CreatureCmd.Heal(player, 3);
            await pit.AfterSideTurnStartLate(CombatSide.Enemy, state.Enemies, state);
            var replay = ledger.Capture(state, ended: true);
            RequireBossState(replay.HpLost == 20 && replay.DirectKillHpLost == 17 && replay.UnattributedHpLoss == 0,
                $"Native replay loss={replay.HpLost}, direct={replay.DirectKillHpLost}, unattributed={replay.UnattributedHpLoss}");
            RequireBossState(end.PlayerDead && end.CumulativePlayerHpLost == 17 && player.IsDead &&
                BattleDamageTracker.Observe(state).HpLostSoFar == 20, "Solo Sandpit total differs from native observed cost");
        }
        finally { end.ReleaseSimulator(); }
        _completedChecks.Add("SoloSandpit:block=99:directLoss=17:damage=3:healing=3:nativeLoss=20");
    }

    private async Task AssertTeamSandpitAsync(CombatState state)
    {
        var worm = state.Enemies.Single();
        var seats = state.Players;
        RequireBossState(seats.Count == 3 && worm.Monster!.Id.Entry == "THE_INSATIABLE", "Expected three-seat sandworm");
        ConfigureMonsterMove(worm, new() { MoveId = "SALIVATE_MOVE" });
        worm.SetCurrentHpInternal(1);
        int[] hp = [54, 47, 14];
        for (int i = 0; i < seats.Count; i++)
        {
            await ClearPlayerPilesAsync(seats[i]);
            seats[i].Creature.SetCurrentHpInternal(hp[i]);
            SetEnergy(seats[i], 3);
            if (i == 1) continue;
            var pit = (SandpitPower)ModelDb.Power<SandpitPower>().ToMutable();
            pit.Target = seats[i].Creature;
            await PowerCmd.Apply(new ThrowingPlayerChoiceContext(), pit, worm, 1, worm, null);
        }
        await InjectCardAsync(state, seats[0], new() { CardId = "FRANTIC_ESCAPE" });
        await InjectCardAsync(state, seats[0], new() { CardId = "DEFEND_IRONCLAD" });
        await InjectCardAsync(state, seats[1], new() { CardId = "STRIKE_IRONCLAD" });
        var decision = TeamDecisionRoot.Capture(state);
        var thirdPit = worm.Powers.OfType<SandpitPower>().Single(p => p.Target == seats[2].Creature);
        try
        {
            thirdPit.Target = seats[1].Creature;
            RequireBossState(TeamDecisionRoot.Capture(state, captureBranch: false).Fingerprint != decision.Fingerprint,
                "Changing only the non-local Sandpit target must invalidate the shared plan");
        }
        finally { thirdPit.Target = seats[2].Creature; }
        var root = decision.NativeRoot!;
        TeamNativePotionBranch End(TeamNativePotionBranch branch) => branch.EndRound()
            ?? throw new InvalidOperationException($"Sandpit transition: {branch.RoundBoundaryReason}");
        var swallowed = End(root);
        var p1 = seats[0].Creature;
        var p3 = seats[2].Creature;
        var costs = swallowed.Members();
        RequireBossState(costs.Select(m => m.HpAfter).SequenceEqual([0, 47, 0]) &&
            costs.Select(m => m.HpLost).SequenceEqual([54, 0, 14]) &&
            costs.Select(m => m.DirectKillHpLost).SequenceEqual([54, 0, 14]) &&
            Shadow(swallowed).GetDamageHpLost(p1) == 0 && root.Members().All(m => m.HpLost == 0),
            "Swallow costs, seats, or fork isolation differ");

        var edges = root.Successors(default).ToArray();
        var escape = edges.Single(e => e.Action.ItemId == "FRANTIC_ESCAPE");
        var defend = edges.Single(e => e.Action.ItemId == "DEFEND_IRONCLAD");
        var strike = edges.Single(e => e.Action.ItemId == "STRIKE_IRONCLAD");
        var escaped = End(escape.Branch);
        var defended = End(defend.Branch);
        RequireBossState(escaped.Members().Select(m => m.HpAfter).SequenceEqual([54, 47, 0]) &&
            escaped.Members().Sum(m => m.HpLost) == 14 && defended.Members().Sum(m => m.DirectKillHpLost) == 68 &&
            strike.Branch.Won && strike.Branch.Members().All(m => m.HpAfter > 0 && m.HpLost == 0), "Escape/block/source kill");
        var policy = new TeamRolloutPolicy();
        policy.ObserveEnd(root, swallowed);
        RequireBossState(policy.Score(root, escape.Branch, [escape.Action], 0, 0) >
            policy.Score(root, defend.Branch, [defend.Action], 0, 0), "Rollout failed to value escape over block");

        var ordinary = root.ForkForProof();
        ordinary.Simulator.Damage(p3, 999, ValueProp.Unblockable | ValueProp.Unpowered, worm);
        ordinary.Simulator.Kill(p3, force: true);
        RequireBossState(Shadow(ordinary).GetDamageHpLost(p3) == 14 && Shadow(ordinary).GetDirectKillHpLost(p3) == 0 &&
            End(ordinary).Members().Sum(m => m.HpLost) == 68, "Ordinary lethal double-counted");
        swallowed.Simulator.Kill(p1, force: true);
        RequireBossState(Shadow(swallowed).GetDirectKillHpLost(p1) == 54, "Repeated kill double-counted");

        var petBranch = root.ForkForProof();
        var petCombat = Shadow(petBranch);
        petCombat.SummonOsty(petBranch.Simulator, seats[0], 9);
        var pet = petCombat.GetOsty(seats[0])!;
        petBranch.Simulator.Kill(pet, force: true);
        RequireBossState(petCombat.GetDirectKillHpLost(pet) == 9 && petBranch.Members().All(m => m.HpLost == 0),
            "Osty's direct kill was charged to its owner");

        var ends = seats.Select(p => new TeamAction(p.NetId, "End", "", null)).ToArray();
        RequireBossState(TeamPotionSearch.TryReplayDetailed(decision, ends, out var replay, out _, out _) &&
            replay.Select(m => (m.HpLost, m.DirectKillHpLost)).SequenceEqual(costs.Select(m => (m.HpLost, m.DirectKillHpLost))),
            "Team replay changed casualty costs");
        var partial = new TeamSearchResult(ends, costs, null, false, false, 0);
        var saved = partial with { Members = escaped.Members() };
        var win = partial with { Won = true, Terminal = true, Actions = [strike.Action], Members = strike.Branch.Members() };
        var worker = new TeamWorkerCandidate(decision.BattleId, decision.Fingerprint, partial);
        var wire = JsonSerializer.Deserialize<TeamWorkerCandidate>(JsonSerializer.SerializeToUtf8Bytes(worker))!.Result;
        var ids = seats.Select(p => p.NetId).ToArray();
        var envelope = new TeamAdviceEnvelope(TeamAdviceProtocol.Version, decision.BattleId, decision.Fingerprint, 1,
            ids[1], ids.Select(id => new TeamAdviceAction(id, "EndTurn", "", "")).ToArray(), "", costs.Select(TeamAdvicePlayerCost.FromOutcome).ToArray());
        RequireBossState(TeamAdviceProtocol.Version == 4 &&
            TeamAdviceProtocol.Encode(envelope with { Version = 3 }, "a", "b", ids) == null, "Stale v3 advice accepted");
        var packet = TeamAdviceProtocol.Encode(envelope, "a", "b", ids)!;
        var shared = TeamAdviceProtocol.Decode(packet, "a", "b", ids[1], ids, decision.BattleId, decision.Fingerprint);
        RequireBossState(shared != null && shared.Costs.Select(m => (m.HpLoss, m.DirectKillHpLost, m.HpAfter))
            .SequenceEqual(costs.Select(m => (m.HpLost, m.DirectKillHpLost, m.HpAfter))), "Shared advice dropped casualty costs");
        RequireBossState(TeamAdviceSearch.Compare(win, saved) < 0 && TeamAdviceSearch.Compare(saved, partial) < 0 &&
            wire.Members.Select(m => m.DirectKillHpLost).SequenceEqual([54, 0, 14]), "Team ranking or worker serialization");
        var found = TeamAdviceSearch.SearchAdaptive(decision, 256, TimeSpan.FromSeconds(2), default, null, seed: 11);
        RequireBossState(found.Won && found.Members.All(m => m.HpLost == 0 && m.HpAfter > 0), "Search lost all-survivor kill");

        // At 12 HP the worm needs a second Strike after the first enemy phase.
        worm.SetCurrentHpInternal(12);
        await InjectCardAsync(state, seats[2], new() { CardId = "FRANTIC_ESCAPE" });
        var rescueRoot = TeamDecisionRoot.Capture(state);
        var rescue = TeamAdviceSearch.SearchAdaptive(rescueRoot, 1024, TimeSpan.FromSeconds(4), default, null, seed: 11);
        RequireBossState(rescue.Won && rescue.TurnsAdvanced >= 1 && rescue.Members.All(m => m.HpAfter > 0 && m.HpLost == 0) &&
            rescue.Actions.Where(a => a.ItemId == "FRANTIC_ESCAPE").Select(a => a.ActorId).Distinct().Count() == 2 &&
            TeamPotionSearch.TryReplayDetailed(rescueRoot, rescue.Actions, out var liveCosts, out _, out _) &&
            liveCosts.All(m => m.HpAfter > 0 && m.HpLost == 0), $"Cross-round rescue failed, won={rescue.Won}, actions={string.Join(',', rescue.Actions.Select(a => a.ItemId))}");
        using var ledger = new TeamHealthLedger(state);
        var survivor = seats[1].Creature;
        await CreatureCmd.Damage(new ThrowingPlayerChoiceContext(), survivor, 3,
            ValueProp.Unblockable | ValueProp.Unpowered, worm);
        await CreatureCmd.Heal(survivor, 3);
        // Native removal invokes EatPlayerTrigger/CreatureCmd.Kill for each targeted seat.
        foreach (var pit in worm.Powers.OfType<SandpitPower>().ToArray())
            await pit.AfterSideTurnStartLate(CombatSide.Enemy, state.Enemies, state);
        ledger.Freeze();
        ledger.Verify(costs.Select(m => m.PlayerId == seats[1].NetId
            ? m with { HpLost = m.HpLost + 3, HpRecovered = m.HpRecovered + 3 } : m).ToArray());
        RequireBossState(seats.Select(p => p.Creature.CurrentHp).SequenceEqual(costs.Select(m => m.HpAfter)),
            "Native forced deaths differ from end-round replay");
        _completedChecks.Add($"TeamSandpit:full=68:escape=14:kill=0:ordinary=14:replay:worker:search={found.Transitions}:twoEscapes={rescue.Transitions}:pet=9");
    }
}
