using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Combat;
using CombatSolver.Engine.InCombat.Mirrors;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal static class PlayerTurnEndLifecycle
{
    public static bool RunPhaseTwo(
        CombatPredictionSimulator simulator,
        SimulatedCombatState combat,
        IReadOnlyList<Creature> participants,
        int etherealExhaustCount = 0)
    {
        if (!CorePowerSupport.TriggerPlayerRegularSideTurnEndEffects(
                simulator, combat, participants, etherealExhaustCount)
            || !TurnStartRelicSupport.TriggerAfterSideTurnEnd(
                simulator, combat, participants, etherealExhaustCount)
            || !HookMirrors.AfterSideTurnEndLate(simulator, CombatSide.Player, participants))
        {
            return false;
        }
        combat.NormalizeCardAfflictions(simulator);
        foreach (Creature participant in participants)
            if (participant.Player is { } player)
                simulator.State.GetPlayerCombatState(player).Phase = PlayerTurnPhase.None;
        return true;
    }

    public static bool RunPhaseOne(
        CombatPredictionSimulator simulator,
        SimulatedCombatState combat,
        Player player,
        IReadOnlyList<Creature> participants)
    {
        if (!BeginPhaseOne(simulator, combat, player, participants)) return false;
        IReadOnlyList<Player> ending = combat.Players.Count == 1
            ? combat.Players : participants.Where(c => c.Player != null).Select(c => c.Player!).ToArray();
        foreach (var member in ending)
        {
            simulator.SimulateAutoPostPlay(member);
            if (simulator.HasPendingChoice) return false;
        }
        return FinishPhaseOne(simulator, combat, participants, ending);
    }

    internal static bool BeginPhaseOne(CombatPredictionSimulator simulator, SimulatedCombatState combat,
        Player player, IReadOnlyList<Creature> participants)
    {
        simulator.State.GetPlayerCombatState(player).Phase = PlayerTurnPhase.End;
        EndTurnPowerSupport.TriggerVeryEarly(combat, participants);
        if (combat.HasPendingChoice) return false;
        TurnStartRelicSupport.TriggerBeforeSideTurnEnd(simulator, combat, participants);
        return !combat.HasPendingChoice;
    }

    internal static bool FinishPhaseOne(CombatPredictionSimulator simulator, SimulatedCombatState combat,
        IReadOnlyList<Creature> participants, IReadOnlyList<Player> ending)
    {
        int turn = combat.GetPlayerTurnNumber(ending[0]);
        if (!simulator.SimulateBeforeSideTurnEnd(turn, ending)) return false;
        if (simulator.IsOverOrEnding) return true;
        // Native DoTurnEnd runs each seat's orbs immediately before that seat's hand.
        foreach (var member in ending)
        {
            if (!OrbLifecycleSupport.TriggerBeforeTurnEnd(simulator, combat, member) || combat.HasPendingChoice ||
                !simulator.DoTurnEnd(member)) return false;
        }
        simulator.CheckWinCondition(turn);
        CorePowerSupport.CompletePlayerEarlySideTurnEndEffects(combat, participants);
        return !combat.HasPendingChoice;
    }
}
