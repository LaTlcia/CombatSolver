using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamDownedEyeAsync(CombatState state)
    {
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!saves.SeenFtue("shuffle_ftue")) saves.MarkFtueAsComplete("shuffle_ftue");
        var owner = state.Players[2];
        await InjectRelicAsync(owner, new() { RelicId = "PAELS_EYE" });
        var eye = owner.Relics.Single(r => r.Id.Entry == "PAELS_EYE");
        await eye.AfterSideTurnStart(CombatSide.Player, state.Players.Select(p => p.Creature).ToArray(), state);
        var root = TeamDecisionRoot.Capture(state).NativeRoot!;
        var sim = root.Simulator.Fork();
        var before = (SimulatedCombatState)root.Simulator.State.CombatState;
        var shadow = (SimulatedCombatState)sim.State.CombatState;
        if (!MegaCrit.Sts2.Core.Hooks.Hook.ShouldTakeExtraTurn(state, owner, out var liveSource) || liveSource != eye ||
            !CombatSolver.Engine.InCombat.Mirrors.HookMirrors.ShouldTakeExtraTurn(sim, shadow, owner))
            throw new InvalidOperationException("Pael's Eye must qualify before knockdown.");
        if (!sim.Kill(owner.Creature, force: true)) throw new InvalidOperationException("Forecast knockdown failed.");
        await MegaCrit.Sts2.Core.Commands.CreatureCmd.Kill(owner.Creature, force: true);
        await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
        bool native = MegaCrit.Sts2.Core.Hooks.Hook.ShouldTakeExtraTurn(state, owner, out _);
        bool forecast = CombatSolver.Engine.InCombat.Mirrors.HookMirrors.ShouldTakeExtraTurn(sim, shadow, owner);
        bool parent = CombatSolver.Engine.InCombat.Mirrors.HookMirrors.ShouldTakeExtraTurn(root.Simulator, before, owner);
        _completedChecks.Add($"DownedEye:hooks={owner.IsActiveForHooks}/{sim.State.GetPlayerCombatState(owner).HooksActive}:extraNative={native}:extraForecast={forecast}:parent={parent}");
        if (native || forecast || !parent || owner.IsActiveForHooks)
            throw new InvalidOperationException("Forecast granted an inactive player's extra turn or changed the live sibling.");
        var actual = TeamNativePotionBranch.Capture(state);
        if (!actual.EndingPlayers().SequenceEqual(root.EndingPlayers().Where(id => id != owner.NetId)))
            throw new InvalidOperationException("Wrong native decision owners after knockdown.");
        foreach (var p in state.Players)
            AssertSnapshotEqual(CaptureSimulated(sim, shadow, p, state.Enemies.Single(), false),
                CaptureActual(state, p, state.Enemies.Single(), false), "DeadPaelsEye", $"P{p.NetId}");
        var reason = TeamRoundTransition.Advance(sim, shadow, new HashSet<uint>(), [], [], out var extra);
        if (reason != null || extra.Length != 0) throw new InvalidOperationException($"Unsettled round after knockout: {reason}.");
        int initialRound = state.RoundNumber;
        int? enemyExtraCount = null;
        int[] nextHp = [];
        await ObserveNativeSideSwitchAsync(state, current =>
        {
            if (current.CurrentSide == CombatSide.Enemy && current.RoundNumber == initialRound)
                enemyExtraCount = CombatManager.Instance.PlayersTakingExtraTurn.Count;
            if (current.CurrentSide != CombatSide.Player || current.RoundNumber != initialRound + 1) return false;
            nextHp = current.Players.Select(p => p.Creature.CurrentHp).ToArray();
            return true;
        });
        if (enemyExtraCount != 0 || shadow.RoundNumber != initialRound + 1 ||
            !nextHp.SequenceEqual(state.Players.Select(p => sim.State.GetCreature(p.Creature).CurrentHp)))
            throw new InvalidOperationException($"Dead Eye side switches or HP diverged: extra={enemyExtraCount}, hp={string.Join("/", nextHp)}.");
        _completedChecks.Add($"DownedEye:round={initialRound + 1}:enemyExtra={enemyExtraCount}:hp={string.Join("/", nextHp)}:allSeatsNative");
    }

    private async Task AssertTeamDownedPastryAsync(CombatState state)
    {
        var owner = state.Players[2];
        var ally = state.Players[1];
        foreach (var player in new[] { ally, owner })
        {
            await InjectRelicAsync(player, new() { RelicId = "LUNAR_PASTRY" });
            SetStars(player, 0);
        }
        owner.Creature.SetCurrentHpInternal(1);
        await InjectCardAsync(state, owner, new() { CardId = "BURN" });
        var sim = TeamNativePotionBranch.Capture(state).Simulator;
        var shadow = (SimulatedCombatState)sim.State.CombatState;
        var participants = state.Players.Select(p => p.Creature).ToArray();
        if (!PlayerTurnEndLifecycle.RunPhaseOne(sim, shadow, state.Players[0], participants) ||
            sim.State.GetCreature(owner.Creature).IsAlive || sim.State.GetPlayerCombatState(owner).HooksActive)
            throw new InvalidOperationException("Expected Burn to knock out P3 during end-turn phase one.");
        foreach (var p in state.Players)
            CorePowerSupport.FlushPlayerHandAtTurnEnd(sim, shadow, p);
        if (!PlayerTurnEndLifecycle.RunPhaseTwo(sim, shadow, participants))
            throw new InvalidOperationException("Unexpected end-turn phase two boundary.");
        int[] predicted = state.Players.Select(p => sim.State.GetPlayerCombatState(p).Stars).ToArray();
        int[] actual = [];
        bool active = true;
        await ObserveNativeSideSwitchAsync(state, current =>
        {
            if (current.CurrentSide != CombatSide.Enemy) return false;
            actual = current.Players.Select(p => p.PlayerCombatState!.Stars).ToArray();
            active = owner.IsActiveForHooks;
            return true;
        });
        _completedChecks.Add($"DownedPastry:starsNative={string.Join("/", actual)}:starsForecast={string.Join("/", predicted)}:P3Active={active}");
        if (active || actual[1] != ally.Relics.Single(r => r.Id.Entry == "LUNAR_PASTRY").DynamicVars.Stars.IntValue
            || actual[2] != 0 || !actual.SequenceEqual(predicted))
            throw new InvalidOperationException("Wrong Lunar Pastry activation after the owner's end-turn Burn.");
    }

    // Fake multiplayer can auto-advance a new turn when a downed seat is readied.
    // Capture the requested side switch synchronously, before that next turn advances.
    private async Task ObserveNativeSideSwitchAsync(CombatState state, Func<CombatState, bool> capture)
    {
        bool done = false;
        void OnTurnEnded(CombatState current)
        {
            if (!done) done = capture(current);
        }
        CombatManager.Instance.TurnEnded += OnTurnEnded;
        try
        {
            var first = state.Players.First(p => p.Creature.IsAlive);
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(
                new EndPlayerTurnAction(first, first.PlayerCombatState!.TurnNumber));
            while (!done)
            {
                EnsureWithinDeadline();
                await NextFrameAsync();
            }
        }
        finally
        {
            CombatManager.Instance.TurnEnded -= OnTurnEnded;
        }
    }
}
