using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Runs;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamEnemyMoveMatrixAsync(ScenarioContext scenario)
    {
        int failures = 0;
        foreach (var check in _request.MonsterMoveChecks)
        {
            var state = scenario.CombatState;
            var key = $"{state.Players.Count}/{check.MonsterId}/{check.MoveId}";
            SetStage($"team_move_{key.Replace('/', '_')}");
            try
            {
                await EnsureMonsterExistsAsync(state, check.MonsterId, check.SpawnInitialMoveId);
                var enemy = ResolveMonsterMoveTarget(state, check);
                if (enemy.Monster is MegaCrit.Sts2.Core.Models.Monsters.KnowledgeDemon &&
                    check.MoveId == "CURSE_OF_KNOWLEDGE_MOVE")
                {
                    await AssertTeamEnemyChoicesAsync(state);
                    _completedChecks.Add($"TeamMovePassed:{key}");
                    continue;
                }
                if (enemy.Monster is MegaCrit.Sts2.Core.Models.Monsters.BowlbugRock && check.MoveId == "STUNNED")
                {
                    await SetBlockAsync(state.Players[0].Creature, 99);
                    var headbutt = ConfigureMonsterMove(enemy, new() { MoveId = "HEADBUTT_MOVE" });
                    await headbutt.PerformMove();
                    await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
                    enemy.PrepareForNextTurn(state.PlayerCreatures, false);
                    if (headbutt.NextMove.Id != check.MoveId) throw new InvalidOperationException($"Expected native stun; found {headbutt.NextMove.Id}.");
                }
                var monster = enemy.Monster!.NextMove.Id == check.MoveId ? enemy.Monster : ConfigureMonsterMove(enemy, check);
                for (int seat = 0; seat < state.Players.Count; seat++)
                {
                    var member = state.Players[seat].Creature;
                    await CreatureCmd.SetCurrentHp(member, member.MaxHp);
                    await SetBlockAsync(member, seat * 3);
                }
                TeamNativePotionBranch branch;
                using (BranchMonsterStaticSnapshot.AllowUnreachableConditionalsForTesting())
                    branch = TeamNativePotionBranch.Capture(state);
                var sim = branch.Simulator;
                var shadow = (SimulatedCombatState)sim.State.CombatState;
                MoveStateSnapshot[] predicted;
                using (SimulationNotificationIsolation.Enter())
                {
                    string? reason = TeamRoundTransition.ResolveEnemyMove(sim, shadow, new HashSet<uint>(),
                        state.Players.Select(p => p.Creature).ToArray(), enemy, shadow.CurrentMonsterMove(enemy));
                    if (reason != null) throw new InvalidOperationException($"Move boundary: {reason}");
                    predicted = state.Players.Select(p => CaptureSimulated(sim, shadow, p, enemy, false)).ToArray();
                }
                await monster.PerformMove();
                await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
                for (int seat = 0; seat < state.Players.Count; seat++)
                    AssertSnapshotEqual(predicted[seat], CaptureActual(state, state.Players[seat], enemy, false),
                        $"TeamMoveSeat{seat + 1}", key);
                _completedChecks.Add($"TeamMovePassed:{key}");
            }
            catch (Exception ex)
            {
                failures++;
                string message = ex.GetBaseException().Message;
                _completedChecks.Add($"TeamMoveFailed:{key}:{message}");
            }
        }
        if (failures > 0) throw new InvalidOperationException($"{failures} team move matrix checks failed.");
    }
}
