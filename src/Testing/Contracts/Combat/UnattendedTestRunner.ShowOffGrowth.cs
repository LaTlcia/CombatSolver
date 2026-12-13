using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Mirrors.Hooks.Card;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertShowOffGrowthAsync(CombatState combat, Player player)
    {
        await ClearOrderedEffectFixtureAsync(combat, player);
        var enemy = combat.Enemies[0];
        if (combat.Enemies.Count != 2)
            throw new InvalidOperationException("Show Off contract requires two enemies.");
        if (!ArrowCmd.PlayerHasAnyArrows(player)) ArrowCmd.GainArrowSlot(player);
        await CreatureCmd.SetMaxHp(enemy, 15);
        await CreatureCmd.SetCurrentHp(enemy, 15);
        await InjectPowerAsync(combat, player, new() { PowerId = "DISLIKE_YOU_POWER", Target = "Enemy", Amount = 20 });
        SetEnergy(player, 20);
        await InjectCardAsync(combat, player, new()
            { CardId = "SHOW_OFF", Pile = "Hand", Count = 2, TreatAsDeckCard = true });
        await InjectCardAsync(combat, player, new() { CardId = "FOOLISH_SHOT", Pile = "Hand" });
        var sources = player.PlayerCombatState!.Hand.Cards.OfType<ShowOff>().ToArray();
        GrowthValues budget = new(ShowOff: 4);
        if (GrowthOpportunityPolicy.Capture(combat).RequiredRewards.ShowOff != 2
            || SolverSettings.RoundTripForTesting(SolverSettings.Current with { GrowthBudgets = budget })
                .GrowthBudgets != budget)
            throw new InvalidOperationException("Show Off growth target or budget persistence changed.");
        if (_host != null)
        {
            using SolverGrowthStrategyPanel panel = new();
            if (panel.FindChild(nameof(GrowthSource.ShowOff), recursive: true, owned: false) is not Godot.SpinBox)
                throw new InvalidOperationException("Show Off growth row is missing.");
        }
        foreach (var card in sources) await PlayNativeCardAsync(card, null);
        if (GrowthOpportunityPolicy.Capture(combat).RequiredRewards.ShowOff != 2)
            throw new InvalidOperationException("Active Show Off powers lost their growth opportunities.");
        var root = CombatRootSnapshot.Capture(combat);
        var parent = root.ForkSimulator();
        var child = parent.Fork();
        var sibling = parent.Fork();
        var initial = CaptureActual(combat, player, enemy);
        var shot = FindActualHandCard(player, "FOOLISH_SHOT", 0);
        var counters = new PredictionStateStore();
        var nib = (PenNib)ModelDb.Relic<PenNib>().ToMutable();
        var pending = counters.Get(nib, () => new PenNibPredictionState(nib));
        if (!counters.SupportsManualCardChoiceContinuation || !parent.StateStore.SupportsManualCardChoiceContinuation)
            throw new InvalidOperationException("Idle Pen Nib or Aim blocked a selection.");
        pending.AttackToDouble = shot;
        if (counters.SupportsManualCardChoiceContinuation)
            throw new InvalidOperationException("Active Pen Nib cannot be copied across a selection.");

        var unrelated = parent.Fork();
        DamageCmd.Attack(100m).FromCard(unrelated.State.FindCard(shot)!.Preview, null)
            .Targeting(enemy).Simulate(unrelated);
        var unarmed = (SimulatedCombatState)unrelated.State.CombatState;
        if (!unrelated.State.GetCreature(enemy).IsDead || unarmed.GrowthRewards.ShowOff != 0
            || unarmed.EffectivePowers().Count(p => p is ShowOffPower) != sources.Length)
            throw new InvalidOperationException("A kill without a shot must not consume or grow Show Off.");
        _ = unrelated.Fork();

        var shadow = (SimulatedCombatState)child.State.CombatState;
        PlaySimulatedCard(child, shadow, child.State.FindCard(shot)!, enemy, combat.Enemies);
        if (shadow.GrowthRewards.ShowOff != 2 || budget.Credit(shadow.GrowthRewards) != 8
            || sources.Any(card => card.IncreasedAim != 0 || ((ShowOff)card.DeckVersion!).IncreasedAim != 0))
            throw new InvalidOperationException($"Show Off branch changed live state or credit: arrows={parent.AvailableArrows(player)} rewards={shadow.GrowthRewards.ShowOff} hp={child.State.GetCreature(enemy).CurrentHp}.");
        _ = child.Fork();
        await PlayNativeCardAsync(shot, enemy);
        AssertSnapshotEqual(CaptureSimulated(child, shadow, player, enemy), CaptureActual(combat, player, enemy),
            _request.ScenarioId, "NativePermanentGrowth");
        if (sources.Any(card => card.IncreasedAim != card.DynamicVars["ShowOffPower"].IntValue
            || ((ShowOff)card.DeckVersion!).IncreasedAim != card.IncreasedAim))
            throw new InvalidOperationException("Native Show Off did not grow each permanent source.");
        foreach (var branch in new[] { parent, sibling })
        {
            var state = (SimulatedCombatState)branch.State.CombatState;
            AssertSnapshotEqual(initial, CaptureSimulated(branch, state, player, enemy),
                _request.ScenarioId, "ShowOffForkIsolation");
            if (state.GrowthRewards.ShowOff != 0)
                throw new InvalidOperationException("Show Off growth leaked into a sibling.");
        }
        _completedChecks.Add("ShowOffGrowth:PermanentSources:PowerReferenceFork:LiveAdvance:Budgets:UnrelatedKill:NativeReplay");
    }

    private async Task AssertSoloArrowChoiceAsync(CombatState combat, Player player)
    {
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var id in new[] { "SIMPLETON_POWER", "ENCORE_POWER", "AIM_POWER" })
            await InjectPowerAsync(combat, player, new() { PowerId = id, Target = "Player", Amount = 1 });
        await InjectCardAsync(combat, player, new() { CardId = "SEEKER_STRIKE", Pile = "Hand" });
        foreach (var id in new[] { "FOOLISH_SHOT", "DEFEND_FOOL", "STRIKE_FOOL" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Draw" });

        var root = TeamNativePotionBranch.Capture(combat);
        var outcomes = root.EndRoundSuccessors(default).ToArray();
        if (outcomes.Length != 3 || root.HasUnresolvedSuccessors)
            throw new InvalidOperationException($"Simpleton failed to resolve Seeker Strike: {outcomes.Length}, {root.RoundBoundaryReason}.");
        foreach (var (tokens, result) in outcomes)
        {
            if (tokens is not { Length: > 0 } || result.LastRoundChoices.Single().Chooser != player.NetId
                || TeamRoundTransition.ValidateSettledBoundary(result.Simulator) != null
                || !root.EndRoundSuccessors(default, tokens).Any())
                throw new InvalidOperationException("Solo automatic selection did not replay against its seat and panel.");
        }
        _completedChecks.Add("SeekerStrike:Simpleton:Encore:SoloSeat:AllChoices:Replay");
    }

    private async Task AssertFoolArrowMirrorsAsync(CombatState combat, Player player)
    {
        await ClearOrderedEffectFixtureAsync(combat, player);
        string[] ids = ["CHO_READY", "KI_WHIP", "HARMONIC_SHIELD", "WAH_SYMPHONY",
            "DISLIKE_YOU", "SHOW_OFF", "STRIKE_FOOL", "FOOLISH_SHOT"];
        foreach (var id in ids)
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand" });
        SetEnergy(player, 20);
        var simulator = CombatRootSnapshot.Capture(combat).ForkSimulator();
        var enemy = combat.Enemies[0];
        foreach (var id in ids)
        {
            var card = FindActualHandCard(player, id, 0);
            var target = card is KiWhip or DislikeYou or StrikeFool or FoolishShot ? enemy : null;
            var state = (SimulatedCombatState)simulator.State.CombatState;
            PlaySimulatedCard(simulator, state, simulator.State.FindCard(card)!, target, combat.Enemies);
            if (!await PlayNativeCardAsync(card, target))
                throw new InvalidOperationException($"Fool verification rejected {id}.");
            foreach (var opponent in combat.Enemies)
                AssertSnapshotEqual(CaptureSimulated(simulator, state, player, opponent),
                    CaptureActual(combat, player, opponent), _request.ScenarioId, id);
            if (id == "STRIKE_FOOL" && (!player.Creature.HasPower<ShowOffPower>() || !enemy.HasPower<DislikeYouPower>()))
                throw new InvalidOperationException("A regular attack consumed an arrow power.");
            if (state.GrowthRewards.ShowOff != 0 || TeamRoundTransition.ValidateSettledBoundary(simulator) is not null)
                throw new InvalidOperationException($"Unexpected growth or uncovered Fool effect during {id}.");
            simulator = simulator.Fork();
        }
        if (enemy.IsDead || player.Creature.HasPower<ShowOffPower>() || enemy.HasPower<DislikeYouPower>())
            throw new InvalidOperationException("A nonfatal targeted arrow must consume both arrow powers.");
        _completedChecks.Add("Fool:CalculatedBlockGains:CalculatedAoe:RegularAttack:NonlethalShot:NativeReplay");
    }
}
