using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models.Dread.Dominions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamQueenDominionAsync(CombatState state)
    {
        if (state.Dominion is not QueenDominion || state.Players.Count != 2 ||
            state.Players.Any(p => p.Creature.GetPowerAmount<YouAreMinePower>() != 3))
            throw new InvalidOperationException("Queen Dominion did not apply its combat-entry power to both seats.");
        if (!SaveManager.Instance.SeenFtue("shuffle_ftue")) SaveManager.Instance.MarkFtueAsComplete("shuffle_ftue");
        foreach (var p in state.Players)
        {
            await ClearPlayerPilesAsync(p);
            foreach (var id in p == state.Players[0]
                ? new[] { "DECAY", "UPPERCUT", "DEFEND_IRONCLAD", "BASH", "STRIKE_IRONCLAD", "HEADBUTT" }
                : new[] { "SHRUG_IT_OFF", "BODY_SLAM", "TRUE_GRIT", "STOKE", "DUAL_WIELD", "TAUNT" })
                await InjectCardAsync(state, p, new() { CardId = id, Pile = "Discard" });
        }
        var branch = TeamNativePotionBranch.Capture(state);
        var enemy = state.Enemies.Single();
        var predictions = new List<MoveStateSnapshot[]>();
        for (int i = 0; i < 2; i++)
        {
            branch = branch.EndRound() ?? throw new InvalidOperationException(branch.RoundBoundaryReason);
            var sim = branch.Simulator;
            var shadow = (SimulatedCombatState)sim.State.CombatState;
            predictions.Add(state.Players.Select(p => CaptureSimulated(sim, shadow, p, enemy, false)).ToArray());
        }
        foreach (var predicted in predictions)
        {
            int turn = state.Players[0].PlayerCombatState!.TurnNumber;
            foreach (var p in state.Players)
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(p, turn));
            while (state.Players.Any(p => p.PlayerCombatState!.TurnNumber <= turn || p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
            { EnsureWithinDeadline(); await NextFrameAsync(); }
            for (int i = 0; i < state.Players.Count; i++)
            {
                var p = state.Players[i];
                AssertSnapshotEqual(predicted[i], CaptureActual(state, p, enemy, false), "QueenDominion", $"P{i + 1}/T{turn + 1}");
                if (p.Creature.GetPowerAmount<YouAreMinePower>() != 0 ||
                    (turn == 1 && (p.Creature.GetPowerAmount<WeakPower>() != 3 ||
                                   p.Creature.GetPowerAmount<VulnerablePower>() != 3 || p.Creature.GetPowerAmount<FrailPower>() != 3)))
                    throw new InvalidOperationException($"Incorrect Queen Dominion payload at P{i + 1}/T{turn + 1}.");
            }
        }
        _completedChecks.Add("QueenDominion:Dread10:2seats:entryPower:T2T3OrderedPiles:Rng:Powers");
    }
}
