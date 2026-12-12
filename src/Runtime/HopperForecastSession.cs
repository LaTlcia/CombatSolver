using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

// Native state notifications invalidate the decision. Neither forecast can advance the live RNG.
internal static class HopperForecastSession
{
    internal sealed record Position(HopperTheftForecast Actual, HopperTheftForecast? EndNow, string? SoloRoot, string? Boundary = null);
    private static CombatState? _combat;
    private static bool _watched, _dirty;
    private static Position? _position;

    internal static Position? Current(CombatState? state)
    {
        if (!ReferenceEquals(state, _combat))
        {
            if (_watched) CombatManager.Instance.StateTracker.CombatStateChanged -= Changed;
            _combat = state;
            _position = null;
            _watched = state?.Enemies.Any(c => c.Monster is ThievingHopper) == true;
            if (_watched) CombatManager.Instance.StateTracker.CombatStateChanged += Changed;
            _dirty = true;
        }
        if (!_watched || state == null) return null;
        if (state.CurrentSide != CombatSide.Player || CombatManager.Instance.EndingPlayerTurnPhaseOne ||
            CombatManager.Instance.EndingPlayerTurnPhaseTwo || RunManager.Instance.ActionExecutor.IsRunning ||
            !state.Players.Any(p => p.Creature.IsAlive && p.PlayerCombatState?.Phase == PlayerTurnPhase.Play))
        {
            _dirty = true;
            return null;
        }
        if (!_dirty) return _position;
        _dirty = false;
        var actual = HopperTheftForecast.Capture(state);
        if (actual == null) return _position = null;
        bool solo = state.Players.Count == 1;
        string? root = null;
        try
        {
            if (solo) root = ContinuationStamp.CaptureLive(state).StateText;
            if (actual.Attempted) return _position = new(actual, null, root);
            HopperTheftForecast? end;
            if (solo)
            {
                var shadow = new SimulatedCombatState(state);
                using var isolated = SimulationNotificationIsolation.Enter();
                end = LiveEndTurnRiskEvaluator.Evaluate(state.Players[0], shadow, []).HopperForecast;
            }
            else
            {
                var branch = TeamNativePotionBranch.Capture(state);
                using var isolated = SimulationNotificationIsolation.Enter();
                var next = branch.EndRound();
                end = next != null ? HopperTheftForecast.FromBranch(next.Simulator) : null;
            }
            return _position = new(actual, end, root);
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException)
        {
            Entry.Logger.Warn($"[CombatSolver/Hopper] end-turn forecast unavailable: {error.GetType().Name}");
            return _position = new(actual, null, root, error.Message);
        }
    }

    private static void Changed(CombatState state)
    {
        if (ReferenceEquals(_combat, state)) _dirty = true;
    }
}
