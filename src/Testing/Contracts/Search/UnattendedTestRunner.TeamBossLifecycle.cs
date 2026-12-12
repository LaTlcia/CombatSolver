using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private static void RequireBossState(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private static SimulatedCombatState Shadow(TeamNativePotionBranch branch)
        => (SimulatedCombatState)branch.Simulator.State.CombatState;

    private static void KillBoss(TeamNativePotionBranch branch, Creature boss)
    {
        var sim = branch.Simulator;
        var combat = Shadow(branch);
        RequireBossState(sim.Kill(boss, force: true) &&
            CorePowerSupport.ApplyEnemyDeathPowers(sim, combat, combat.KnownEnemies, new HashSet<uint>()), "Boss death interrupted");
        sim.CheckWinCondition(1);
    }

    private static void PerformBossMove(TeamNativePotionBranch branch, Creature boss)
    {
        var sim = branch.Simulator;
        var combat = Shadow(branch);
        var move = combat.CurrentMonsterMove(boss);
        var reason = TeamRoundTransition.ResolveEnemyMove(sim, combat, new HashSet<uint>(),
            combat.PlayerCreatures, boss, move);
        RequireBossState(reason == null, $"Team {move.Move.Id}: {reason}");
        if (!sim.CheckWinCondition(1))
            combat.PrepareMonsterMoveForNextRound(sim, boss, move.Move);
    }

    private async Task AssertTeamBossFormsAsync(CombatState state)
    {
        var boss = state.Enemies.Single();
        RequireBossState(boss.Monster is TestSubject && state.Players.Count == 3 && boss.CurrentHp == 432,
            $"Expected three-seat A10 Act 3 TestSubject, HP={boss.CurrentHp}");
        var route = TeamNativePotionBranch.Capture(state);
        int[] lives = [432, 826, 1220];
        void AssertWindow(TeamNativePotionBranch branch, int revives, int hp, int effective, bool pending)
        {
            var shadow = Shadow(branch);
            var sim = branch.Simulator;
            RequireBossState(branch.EnemyHp == hp && branch.EffectiveEnemyHp == effective &&
                shadow.GetMonsterInt(boss, "_respawns") == revives && !sim.CheckWinCondition(1) &&
                !branch.Won && shadow.CanPerformMonsterMove(sim, boss) && sim.State.IsHittable(boss) == !pending &&
                (shadow.GetPredictedMoveId(boss) == "RESPAWN_MOVE") == pending &&
                (shadow.GetAmount<AdaptablePower>(boss) > 0) == (revives < 2) &&
                (shadow.GetAmount<PainfulStabsPower>(boss) > 0) == (revives == 1 && !pending) &&
                (shadow.GetAmount<NemesisPower>(boss) > 0) == (revives == 2),
                $"Revives={revives} pending={pending}, hp={branch.EnemyHp}/{branch.EffectiveEnemyHp}, move={shadow.GetPredictedMoveId(boss)}");
        }
        AssertWindow(route, 0, lives[0], lives.Sum(), false);
        static StateFingerprint Key(TeamNativePotionBranch branch)
        {
            StateFingerprintBuilder key = new();
            Shadow(branch).AppendFingerprint(ref key, branch.Simulator);
            return key.Finish();
        }
        var left = route.ForkForProof();
        var right = route.ForkForProof();
        var original = Key(route);
        Shadow(left).ForceMonsterMove(boss, "MULTI_CLAW_MOVE");
        Shadow(right).ForceMonsterMove(boss, "MULTI_CLAW_MOVE");
        int hits = Shadow(left).CurrentAttacks(boss).HitCount;
        int extra = Shadow(left).GetMonsterInt(boss, "_extraMultiClawCount");
        Shadow(left).SetMonsterInt(boss, "_extraMultiClawCount", extra + 1);
        RequireBossState(Key(left) != Key(right) && Shadow(left).CurrentAttacks(boss).HitCount == hits + 1 &&
            Shadow(right).CurrentAttacks(boss).HitCount == hits && Key(route) == original,
            "Branch attack counter or fingerprint leaked between forks");
        Shadow(right).SetMonsterInt(boss, "_extraMultiClawCount", extra + 1);
        Shadow(left).SetMonsterInt(boss, "probeB", 5);
        Shadow(left).SetMonsterInt(boss, "probeA", 1);
        Shadow(right).SetMonsterInt(boss, "probeA", 1);
        Shadow(right).SetMonsterInt(boss, "probeB", 5);
        RequireBossState(Key(left) == Key(right) && Key(route) == original, "Counter order affected the state key");
        for (int stage = 0; stage < 2; stage++)
        {
            KillBoss(route, boss);
            boss.SetCurrentHpInternal(1);
            var attacker = state.Players[0];
            await ClearPlayerPilesAsync(attacker);
            SetEnergy(attacker, 3);
            var strike = (await InjectCardAsync(state, attacker, new() { CardId = "STRIKE_IRONCLAD" })).Single();
            var cardRoot = TeamNativePotionBranch.Capture(state);
            var lethal = cardRoot.Successors(default, actorFilter: attacker.NetId).Single(e => e.Action.ItemId == "STRIKE_IRONCLAD").Branch;
            RequireBossState(strike.TryManualPlay(boss), "Native lethal Strike was refused");
            await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
            int future = lives.Skip(stage + 1).Sum();
            var fresh = TeamNativePotionBranch.Capture(state);
            AssertWindow(route, stage, 0, future, true);
            AssertWindow(fresh, stage, 0, future, true);
            AssertWindow(lethal, stage, 0, future, true);
            var nextRound = lethal.EndRound() ?? throw new InvalidOperationException(lethal.RoundBoundaryReason);
            AssertWindow(nextRound, stage + 1, lives[stage + 1], future, false);
            RequireBossState(Shadow(nextRound).GetRecoveredHp(boss) == lives[stage + 1],
                "Reviving the test subject bypassed the healing transaction");
            // Retain an independent fork across a real native transition.
            var frozen = fresh.ForkForProof();
            PerformBossMove(route, boss);
            await boss.Monster!.PerformMove();
            boss.PrepareForNextTurn(state.PlayerCreatures);
            AssertWindow(frozen, stage, 0, future, true);
            PerformBossMove(fresh, boss);
            AssertWindow(route, stage + 1, lives[stage + 1], future, false);
            AssertWindow(fresh, stage + 1, lives[stage + 1], future, false);
            AssertWindow(TeamNativePotionBranch.Capture(state), stage + 1, lives[stage + 1], future, false);
            RequireBossState(boss.CurrentHp == lives[stage + 1] && Shadow(route).GetPredictedMoveId(boss) == boss.Monster.NextMove.Id,
                "Native respawn HP or follow-up differs");
        }
        KillBoss(route, boss);
        RequireBossState(route.Won && route.EffectiveEnemyHp == 0, "Final form did not terminate");
        _completedChecks.Add("TeamForms:432/826/1220:twoPendingRoots:twoRevivedRoots:finalVictory");
    }

    private async Task AssertTeamSteamAsync(CombatState state)
    {
        var boss = state.Enemies.Single();
        RequireBossState(boss.Monster is WaterfallGiant && state.Players.Count == 3, "Expected three-seat WaterfallGiant");
        await PowerCmd.Apply<SteamEruptionPower>(new ThrowingPlayerChoiceContext(), boss, 7, boss, null);
        int locked = boss.GetPowerAmount<SteamEruptionPower>();
        var route = TeamNativePotionBranch.Capture(state);
        RequireBossState(route.EffectiveEnemyHp == boss.CurrentHp, "Incorrect first form");
        static string AiStamp(TeamNativePotionBranch branch)
        {
            var text = new System.Text.StringBuilder();
            Shadow(branch).AppendPredictedMonsterAiContinuation(text);
            return text.ToString();
        }
        var stronger = route.ForkForProof();
        string baseline = AiStamp(route);
        Shadow(stronger).IncreasePressureGun(boss, 1);
        RequireBossState(AiStamp(stronger) != baseline && AiStamp(stronger.ForkForProof()) == AiStamp(stronger) &&
            AiStamp(route) == baseline, "Pressure Gun bonus must survive Fork without changing its parent");
        KillBoss(route, boss);
        await CreatureCmd.Kill(boss, force: true);
        var prepared = TeamNativePotionBranch.Capture(state);
        var opening = prepared.Members().Select(m => m.HpAfter).ToArray();
        TeamNativePotionBranch Advance(TeamNativePotionBranch b)
            => b.EndRound() ?? throw new InvalidOperationException($"Steam boundary: {b.RoundBoundaryReason}");
        foreach (var b in new[] { route, prepared })
            RequireBossState(!b.Won && b.EffectiveEnemyHp == 0 && Shadow(b).GetPredictedMoveId(boss) == "ABOUT_TO_BLOW_MOVE",
                "Preparation root was not preserved");
        var afterFirst = Advance(route);
        var afterSecond = Advance(prepared);
        await boss.Monster!.PerformMove();
        boss.PrepareForNextTurn(state.PlayerCreatures);
        var exploding = TeamNativePotionBranch.Capture(state);
        int[]? losses = null;
        foreach (var b in new[] { afterFirst, afterSecond, exploding })
        {
            RequireBossState(!b.Won && b.EffectiveEnemyHp == 0 && Shadow(b).GetPredictedMoveId(boss) == "EXPLODE_MOVE" &&
                Shadow(b).AdjustMonsterMoveDamage(boss, "EXPLODE_MOVE", 0) == locked &&
                b.Members().Select(m => m.HpAfter).SequenceEqual(opening), $"Steam prepare HP={b.EffectiveEnemyHp} move={Shadow(b).GetPredictedMoveId(boss)} expected={locked}, seats={string.Join(",", b.Members().Select(m => m.HpAfter))}");
            var won = Advance(b);
            var actualLoss = won.Members().Select(m => m.HpLost).ToArray();
            RequireBossState(won.Won && won.EnemyHp == 0 && actualLoss.All(n => n == locked) &&
                (losses == null || losses.SequenceEqual(actualLoss)), "Steam explosion did not hit every seat exactly once");
            losses = actualLoss;
        }
        var unsafeBlast = exploding.ForkForProof();
        unsafeBlast.Simulator.History.RecordRisk(Engine.Common.PredictionRiskReason.MethodNotMirrored);
        RequireBossState(unsafeBlast.EndRound() == null && unsafeBlast.Limits == TeamBoundaryKind.UnsupportedSemantic &&
            unsafeBlast.RoundBoundaryReason?.Contains("未覆盖") == true,
            "Early self-destruct victory bypassed the unresolved hook boundary");
        var mixed = exploding.ForkForProof();
        mixed.Simulator.State.GetCreature(state.Players[1].Creature).GainBlock(3);
        mixed.Simulator.State.GetCreature(state.Players[2].Creature).CurrentHp = 2;
        var mixedBlast = Advance(mixed);
        RequireBossState(mixedBlast.Won && mixedBlast.Members().Select(m => m.HpLost).SequenceEqual([locked, locked - 3, 2])
            && mixedBlast.Members()[2].HpAfter == 0, "Blast must settle block and lethal damage per seat");
        RequireBossState(state.Players.All(p => Shadow(mixedBlast).IncomingAttack(p.Creature) == locked),
            "Attack pressure lost blocked or overkill damage");
        await boss.Monster.PerformMove();
        RequireBossState(boss.IsDead && state.Players.Select(p => p.Creature.CurrentHp).SequenceEqual(opening.Select(n => n - locked)),
            "Native blast outcome differs");
        _completedChecks.Add($"TeamSteam:threeRoots:prepare=0:blast={locked}x3:selfDestruct");
    }

    private static SimulationSnapshot ReplaySoloBossEnd(CombatState state)
    {
        var policy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), state, false, null);
        var solver = new CombatBeamSolver(CombatRootSnapshot.Capture(state), SolverDisplayNames.Capture(state),
            BattleDamageTracker.Observe(state), policy);
        return solver.ReplayEndTurnForTesting();
    }

    private async Task AssertSoloFormsAsync(CombatState state)
    {
        var boss = state.Enemies.Single();
        for (int stage = 0; stage < 2; stage++)
        {
            await CreatureCmd.Kill(boss, force: true);
            var end = ReplaySoloBossEnd(state);
            try
            {
                var shadow = (SimulatedCombatState)end.Simulator.State.CombatState;
                RequireBossState(!end.AllEnemiesDead && shadow.GetMonsterInt(boss, "_respawns") == stage + 1,
                    "Solo replay did not revive the pending form");
                await boss.Monster!.PerformMove();
                boss.PrepareForNextTurn(state.PlayerCreatures);
                var rebuilt = CombatRootSnapshot.Capture(state).ForkSimulator();
                var after = (SimulatedCombatState)rebuilt.State.CombatState;
                RequireBossState(boss.CurrentHp > 0 && boss.CurrentHp == end.Simulator.State.GetCreature(boss).CurrentHp &&
                    after.GetMonsterInt(boss, "_respawns") == stage + 1 && shadow.GetPredictedMoveId(boss) == after.GetPredictedMoveId(boss) &&
                    shadow.EffectiveEnemyHp(boss, end.Simulator.State.GetCreature(boss)) == after.EffectiveEnemyHp(boss, rebuilt.State.GetCreature(boss)),
                    "Solo replay and native post-respawn root differ");
            }
            finally { end.ReleaseSimulator(); }
        }
        _completedChecks.Add("SoloForms:twoPendingReplays:twoRevivedRoots");
    }

    private async Task AssertSoloSteamAsync(CombatState state)
    {
        var boss = state.Enemies.Single();
        var seat = state.Players.Single().Creature;
        await PowerCmd.Apply<SteamEruptionPower>(new ThrowingPlayerChoiceContext(), boss, 7, boss, null);
        int locked = boss.GetPowerAmount<SteamEruptionPower>();
        await CreatureCmd.Kill(boss, force: true);
        for (int phase = 0; phase < 2; phase++)
        {
            var result = ReplaySoloBossEnd(state);
            try
            {
                int expected = phase == 0 ? 0 : locked;
                RequireBossState(result.AllEnemiesDead == (phase == 1) && result.CumulativePlayerHpLost == expected,
                    $"Solo steam phase {phase}, victory={result.AllEnemiesDead}, loss={result.CumulativePlayerHpLost}");
                int before = seat.CurrentHp;
                await boss.Monster!.PerformMove();
                RequireBossState(before - seat.CurrentHp == expected && boss.IsDead == result.AllEnemiesDead, "Native solo blast");
                if (phase == 0) boss.PrepareForNextTurn(state.PlayerCreatures);
            }
            finally { result.ReleaseSimulator(); }
        }
        _completedChecks.Add($"SoloSteam:prepare=0:blast={locked}:selfDestruct");
    }

    private async Task AssertTeamIllusionAsync(CombatState state)
    {
        var fog = state.Enemies.Single(e => e.Monster is Fogmog);
        var monster = ConfigureMonsterMove(fog, new() { MoveId = "ILLUSION_MOVE" });
        await monster.PerformMove();
        var eye = state.Enemies.Single(e => e.Monster is EyeWithTeeth);
        var route = TeamNativePotionBranch.Capture(state);
        KillBoss(route, eye);
        await CreatureCmd.Kill(eye, force: true);
        RequireBossState(!route.Won && Shadow(route).GetPredictedMoveId(eye) == "REVIVE_MOVE" &&
            eye.Monster!.NextMove.Id == "REVIVE_MOVE", "Illusion did not enter revival");
        PerformBossMove(route, eye);
        await eye.Monster!.PerformMove();
        RequireBossState(route.Simulator.State.GetCreature(eye).CurrentHp == eye.CurrentHp &&
            eye.CurrentHp == eye.MaxHp && Shadow(route).GetRecoveredHp(eye) == eye.MaxHp && !route.Won, "Illusion failed to return to full HP");
        _completedChecks.Add("TeamIllusion:EyeWithTeeth:REVIVE_MOVE:fullHp");
    }
}
