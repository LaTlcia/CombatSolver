using CombatSolver.Engine.InCombat.Mirrors;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.ValueProps;

namespace CombatSolver;

internal static class TeamRoundTransition
{
    // Stable identities and scalar counters only. The simulator and death set travel
    // through the same execution Fork as all parked seats, never in this descriptor.
    internal sealed record Progress(Player[] Ending, int Turn, int HistoryStart, int Ethereal,
        Player? FirstStarting = null, ulong[]? Extra = null);

    internal static string? Advance(CombatPredictionSimulator sim, SimulatedCombatState combat,
        ISet<uint> deaths, ulong[] extraPlayers, IReadOnlyList<PlanCardChoice> choices, out ulong[] nextExtra)
        => Advance(sim, combat, deaths, extraPlayers, choices, null, out nextExtra, out _);

    internal static string? Advance(CombatPredictionSimulator sim, SimulatedCombatState combat,
        ISet<uint> deaths, ulong[] extraPlayers, IReadOnlyList<PlanCardChoice> choices,
        Progress? resume, out ulong[] nextExtra, out Progress? paused)
    {
        bool capture = sim.BeginExecutionContinuationCapture();
        combat.BeginActionChoices(choices);
        try
        {
            return AdvanceCore(sim, combat, deaths, extraPlayers, resume, out nextExtra, out paused)
                ?? ValidateSettledBoundary(sim);
        }
        finally
        {
            combat.EndActionChoices();
            if (capture) sim.EndExecutionContinuationCapture();
        }
    }

    private static string? AdvanceCore(CombatPredictionSimulator sim, SimulatedCombatState combat,
        ISet<uint> deaths, ulong[] extraPlayers, Progress? resume, out ulong[] nextExtra, out Progress? paused)
    {
        paused = null;
        nextExtra = resume?.Extra ?? [];
        if (resume?.FirstStarting is { } first) return FinishOpening(sim, combat, first);
        var ending = resume?.Ending ?? combat.Players.Where(p => sim.State.GetCreature(p.Creature).IsAlive
            && (extraPlayers.Length == 0 || extraPlayers.Contains(p.NetId))).ToArray();
        if (ending.Length == 0) return "没有可结束回合的队员";
        var creatures = ending.Select(p => p.Creature).ToArray();
        int turn = resume?.Turn ?? combat.GetPlayerTurnNumber(ending[0]);
        int historyStart = resume?.HistoryStart ?? sim.History.Entries.Count;
        int ethereal = resume?.Ethereal ?? ending.Sum(p => combat.CountEtherealCardsInHand(sim, p));
        combat.SetActionChoiceTiming(PlanChoiceTiming.PlayerTurnEnd);
        if (resume == null)
        {
            if (!PlayerTurnEndLifecycle.BeginPhaseOne(sim, combat, ending[0], creatures))
                return Pending(combat, "玩家回合结束准备");
            var responses = new TeamTurnStartResponses(deaths);
            foreach (var player in ending)
            {
                using (combat.BeginCardExecutionScope(deaths)) sim.SimulateAutoPostPlay(player);
                if (combat.HasPendingChoice && !responses.Park(sim, combat, player, TeamResumePoint.AutoPostPlay))
                    return Pending(combat, "玩家回合结束自动出牌");
            }
            if (!responses.Publish(sim, combat))
            {
                paused = new(ending, turn, historyStart, ethereal);
                return Pending(combat, "玩家回合结束自动出牌");
            }
        }
        if (!PlayerTurnEndLifecycle.FinishPhaseOne(sim, combat, creatures, ending))
            return Pending(combat, "玩家回合结束");
        foreach (var p in ending) combat.CommitHistoryCourseTurn(p);
        combat.NormalizeAeonglassWithers(sim);
        combat.NormalizeCardAfflictions(sim);
        if (!CorePowerSupport.ApplyEnemyDeathPowers(sim, combat, combat.KnownEnemies, deaths))
            return Pending(combat, "玩家回合结束死亡触发");
        if (sim.CheckWinCondition(turn)) return null;
        foreach (var p in ending) CorePowerSupport.FlushPlayerHandAtTurnEnd(sim, combat, p);
        if (!PlayerTurnEndLifecycle.RunPhaseTwo(sim, combat, creatures, ethereal) ||
            !CorePowerSupport.ApplyEnemyDeathPowers(sim, combat, combat.KnownEnemies, deaths))
            return Pending(combat, "弃牌与回合结束能力");
        if (sim.CheckWinCondition(turn)) return null;

        var extra = new List<(Player Player, AbstractModel Source)>();
        foreach (var p in combat.Players)
            if (HookMirrors.ShouldTakeExtraTurn(sim, combat, p, out var source))
                extra.Add((p, source!));
        if (extra.Count == 0)
        {
            combat.SetActionChoiceTiming(PlanChoiceTiming.EnemyTurn);
            var error = EnemyTurn(sim, combat, deaths, turn);
            if (error != null || sim.TerminalStamp.HasValue) return error;
        }
        foreach (var member in combat.Players)
        {
            combat.RecordRelicRoundDamage(sim, member, historyStart);
            if (extra.Count == 0) combat.ClearNoDraw(member.Creature);
        }
        foreach (var (p, source) in extra)
            if (!HookMirrors.AfterTakingExtraTurn(sim, combat, p, source)) return Pending(combat, "额外回合");
        nextExtra = extra.Select(pair => pair.Player.NetId).ToArray();
        IReadOnlyList<Player> starting = extra.Count == 0 ? combat.Players : extra.Select(pair => pair.Player).ToArray();
        combat.SetActionChoiceTiming(PlanChoiceTiming.PlayerTurnStart);
        // No pending seat reaches this barrier. Freeze the completed enemy/ending
        // history once, leaving only active opening work in the forkable suffix.
        using (combat.SuspendExecutionChoicesForStablePrefix()) sim.TrySealStableExecutionPrefix();
        if (!CombatBeamSolver.StartTeamPlayerTurn(sim, combat, starting, extra.Count > 0, deaths))
        {
            if (combat.PendingTurnStartChoice is { TeamSetupCompletedBeforeChoice: true })
                paused = new(ending, turn, historyStart, ethereal, starting[0], nextExtra);
            return Pending(combat, "玩家回合开始");
        }
        return FinishOpening(sim, combat, starting[0]);
    }

    private static string? FinishOpening(CombatPredictionSimulator sim, SimulatedCombatState combat, Player first)
    {
        combat.SetActionChoiceTiming(PlanChoiceTiming.PlayerTurnStart);
        combat.NormalizeAeonglassWithers(sim);
        combat.NormalizeCardAfflictions(sim);
        if (!CombatBeamSolver.SettleReplayActionBoundary(sim, combat)) return Pending(combat, "回合结算");
        sim.CheckWinCondition(combat.GetPlayerTurnNumber(first));
        return null;
    }

    internal static string? ValidateSettledBoundary(CombatPredictionSimulator sim)
    {
        if (!sim.HasRisk) return null;
        var gaps = PredictionCoverage.Collect(sim).Where(gap => !gap.Compensated)
            .Select(gap => $"{gap.SourceId}.{gap.Method}").Distinct().Take(4).ToArray();
        return gaps.Length == 0 ? null : $"回合结算有未覆盖效果：{string.Join("、", gaps)}";
    }

    private static string Pending(SimulatedCombatState combat, string phase)
        => combat.PendingTurnStartChoice is { TeamSetupConflict: { } conflict } ? $"{phase} · {conflict}"
        : combat.PendingTurnStartChoice is { } choice ? $"{phase} · {choice.SourceId}" : phase;

    private static string? EnemyTurn(CombatPredictionSimulator sim, SimulatedCombatState combat,
        ISet<uint> deaths, int turn)
    {
        combat.CurrentSide = CombatSide.Enemy;
        var starting = combat.Enemies.ToArray();
        foreach (var e in starting) combat.BeginSideTurn(e);
        combat.SnapshotPowerAmountsAtTurnStart(starting);
        if (!HookMirrors.BeforeSideTurnStart(sim, CombatSide.Enemy, starting)) return Pending(combat, "敌方开场");
        foreach (var e in starting) ClearBlock(sim, combat, e);
        foreach (var e in starting)
            if (!CorePowerSupport.TriggerAfterBlockCleared(sim, combat, e)) return Pending(combat, "敌方格挡清除");
        if (!combat.TriggerSideTurnStart(sim, CombatSide.Enemy, starting, combat.RoundNumber > 1))
            return Pending(combat, "敌方开场触发");
        if (!Poison(sim, combat, starting) || !CorePowerSupport.ApplyEnemyDeathPowers(sim, combat, combat.KnownEnemies, deaths))
            return Pending(combat, "敌方开场死亡触发");
        if (sim.CheckWinCondition(turn)) return null;

        var performed = new Dictionary<Creature, MoveState>();
        var players = combat.Players.Select(p => p.Creature).ToArray();
        foreach (var e in combat.Enemies.ToArray())
        {
            if (!combat.CanPerformMonsterMove(sim, e)) continue;
            var move = combat.CurrentMonsterMove(e);
            performed[e] = move.Move;
            var failure = ResolveEnemyMove(sim, combat, deaths, players, e, move);
            if (failure != null) return failure;
            if (sim.CheckWinCondition(turn)) return null;
        }
        if (!CorePowerSupport.TriggerEnemySideTurnEndEffects(sim, combat, combat.Enemies.ToArray()) ||
            !CorePowerSupport.ApplyEnemyDeathPowers(sim, combat, combat.KnownEnemies, deaths) ||
            !Poison(sim, combat, players)) return Pending(combat, "敌方收尾");
        if (combat.BattlewornDummyTimedOut) return "战斗时间耗尽";
        if (!sim.CheckWinCondition(turn))
        {
            try { combat.PrepareMonsterMovesForNextRound(sim, performed); }
            catch (MissingMonsterFollowUpException unavailable) { return unavailable.Message; }
        }
        return null;
    }

    internal static string? ResolveEnemyMove(CombatPredictionSimulator sim, SimulatedCombatState combat,
        ISet<uint> deaths, IReadOnlyList<Creature> players, Creature e, ForecastMove move)
    {
        if (!combat.ConsumeStunNextMove(e))
        {
            var monster = e.Monster!;
            if (monster.GetType().Assembly != typeof(MonsterModel).Assembly ||
                (!MonsterMoveEffects.Supports(monster, move.Move.Id) && move.Move.Intents.Any(i =>
                    i is not AttackIntent && i.IntentType is not (IntentType.Stun or IntentType.Sleep or IntentType.Hidden))))
                return $"{monster.Id.Entry}.{move.Move.Id}";
            MonsterMoveSemantics.ApplyForecastMove(sim, combat, move, players[0], deaths, attackTargets: players);
            if (sim.HasPendingChoice) return Pending(combat, $"{monster.Id.Entry}.{move.Move.Id}");
            if (e.CombatId is uint id && sim.State.GetCreature(e).IsAlive) deaths.Remove(id);
        }
        return null;
    }

    private static bool Poison(CombatPredictionSimulator sim, SimulatedCombatState combat, IReadOnlyList<Creature> targets)
    {
        int start = sim.History.Entries.Count;
        if (!CorePowerSupport.TriggerPoison(sim, combat, targets)) return false;
        TriggeredPowerSupport.CompensateHistorySince(sim, combat, start);
        return !combat.HasPendingChoice;
    }

    internal static void ClearBlock(CombatPredictionSimulator sim, SimulatedCombatState combat, Creature creature)
    {
        var state = sim.State.GetCreature(creature);
        if (state.Block <= 0) return;
        if (combat.ShouldClearBlock(creature, out var preventer))
            state.DamageBlock(state.Block, ValueProp.Move);
        else PersistentRelicSupport.TriggerAfterPreventingBlockClear(sim, preventer, creature);
    }
}
