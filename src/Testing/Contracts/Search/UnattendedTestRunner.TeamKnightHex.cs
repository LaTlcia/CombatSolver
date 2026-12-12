using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamKnightHexAsync(CombatState state)
    {
        var player = state.Players[0];
        var actor = MegaCrit.Sts2.Core.Context.LocalContext.GetMe(state)!;
        var foe = state.Enemies.Single();
        await AddMonsterForTestAsync(state, "SpectralKnight", null);
        var caster = state.Enemies.Single(enemy => enemy != foe);
        caster.SetCurrentHpInternal(1);
        await InjectRelicAsync(player, new() { RelicId = "STONE_CALENDAR" });
        var calendar = player.Relics.OfType<StoneCalendar>().Single();
        calendar.DynamicVars[StoneCalendar._damageTurnKey].BaseValue = player.PlayerCombatState!.TurnNumber;
        calendar.DynamicVars.Damage.BaseValue = 1;
        string[] held = ["STRIKE_IRONCLAD", "DEFEND_IRONCLAD", "DUAL_WIELD", "ARMAMENTS",
            "TRUE_GRIT", "STRIKE_IRONCLAD", "DRUM_OF_BATTLE", "STRIKE_IRONCLAD"];
        foreach (var p in state.Players)
        {
            await ClearPlayerPilesAsync(p);
            foreach (var card in held) await InjectCardAsync(state, p, new() { CardId = card });
            await InjectCardAsync(state, p, new() { CardId = "BASH", Pile = "Draw", Count = 6 });
            if (p == actor) await InjectCardAsync(state, p, new() { CardId = "ANTICIPATE" });
            await PowerCmd.Apply<HexPower>(new BlockingPlayerChoiceContext(), p.Creature, 2, caster, null);
            SetEnergy(p, 10);
        }
        var root = TeamNativePotionBranch.Capture(state);
        var played = root.Successors(default, actorFilter: actor.NetId).Single(a => a.Action.ItemId == "ANTICIPATE").Branch;
        var shadow = (SimulatedCombatState)played.Simulator.State.CombatState;
        var order = shadow.EffectivePowers().Where(p => p.Owner == actor.Creature)
            .Select(p => p.Id.Entry).ToArray();
        var next = played.EndRound() ?? throw new InvalidOperationException(played.RoundBoundaryReason);
        var sim = next.Simulator;
        var expected = state.Players.Select(p => CaptureSimulated(sim, (SimulatedCombatState)sim.State.CombatState, p, foe, false)).ToArray();

        var manager = RunManager.Instance;
        var action = new PlayCardAction(actor.PlayerCombatState!.Hand.Cards.Single(c => c.Id.Entry == "ANTICIPATE"), null);
        manager.ActionQueueSynchronizer.RequestEnqueue(action);
        while (!action.CompletionTask.IsCompleted) { EnsureWithinDeadline(); await NextFrameAsync(); }
        await action.CompletionTask;
        if (action.Exception != null) throw new InvalidOperationException("Native Anticipate failed.", action.Exception);
        if (!order.SequenceEqual(actor.Creature.Powers.Select(p => p.Id.Entry)) ||
            !order.TakeLast(2).SequenceEqual(new[] { "DEXTERITY_POWER", "ANTICIPATE_POWER" }))
            throw new InvalidOperationException($"Anticipate listener order differs: predicted [{string.Join(',', order)}].");
        int turn = player.PlayerCombatState.TurnNumber;
        foreach (var p in state.Players)
            manager.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(p, turn));
        while (state.Players.Any(p => p.PlayerCombatState!.TurnNumber <= turn || p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
        { EnsureWithinDeadline(); await NextFrameAsync(); }
        for (int i = 0; i < state.Players.Count; i++)
            AssertSnapshotEqual(expected[i], CaptureActual(state, state.Players[i], foe, false), "TeamKnightHex", $"P{i + 1}");
        if (state.Enemies.Contains(caster) || state.Players.Any(p =>
            !p.PlayerCombatState!.DiscardPile.Cards.TakeLast(held.Length).Select(c => c.Id.Entry).SequenceEqual(held) ||
            p.Creature.GetPowerAmount<HexPower>() != 0 || !p.PlayerCombatState.ExhaustPile.IsEmpty))
            throw new InvalidOperationException("Stone Calendar did not remove Hex before the native ethereal/hand flush.");
        _completedChecks.Add("TeamKnight:AnticipatePowerOrder:StoneCalendarKillsHexCaster:bothSeatsEightCardsDiscarded");
    }
}
