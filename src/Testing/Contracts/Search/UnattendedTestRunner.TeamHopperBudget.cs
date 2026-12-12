using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamHopperBudgetAsync(CombatState state)
    {
        var first = state.Players.First();
        var last = state.Players.Last();
        var enemy = state.Enemies.Single(e => e.Monster is ThievingHopper);
        var stolen = (await InjectCardAsync(state, last, new() { CardId = "BASH", Pile = "Draw", TreatAsDeckCard = true })).Single();
        var swipe = (SwipePower)ModelDb.Power<SwipePower>().ToMutable();
        await swipe.Steal(stolen);
        await PowerCmd.Apply(new ThrowingPlayerChoiceContext(), swipe, enemy, 1, enemy, null);
        foreach (var actor in state.Players)
        {
            await ClearPlayerPilesAsync(actor);
            SetEnergy(actor, 0);
        }
        await CreatureCmd.SetCurrentHp(enemy, 6);
        enemy.Monster!.SetMoveImmediate((MoveState)enemy.Monster.MoveStateMachine!.States["ESCAPE_MOVE"], true);
        await InjectCardAsync(state, first, new() { CardId = "BLOODLETTING" });
        await InjectCardAsync(state, first, new() { CardId = "STRIKE_IRONCLAD" });
        var root = TeamDecisionRoot.Capture(state);
        var check = TeamDecisionRoot.Capture(state);
        var settings = SolverSettings.Current;
        SolverSettings.ApplyForTesting(settings with { BackgroundMode = BackgroundSearchMode.Off, SearchThreads = 1 });
        try
        {
            var profile = SolverSearchProfile.Default with { MaxExpandedNodes = 2400, SoftTimeBudgetMilliseconds = 4000 };
            foreach (var allowance in new[] { 2, 3, 4 })
            {
                var options = TeamSearchOptions.Default with { HopperRecoveryHpAllowance = allowance };
                TeamSearchResult? chosen = null;
                await Task.Run(() => TeamSearchSession.RunAsync(root, check, null, profile, options, null,
                    result => chosen = result, () => { }, default));
                if (chosen is not { Won: true, HopperRoutes.Recovery.Loss: 3, HopperRoutes.Escape.Loss: 0 } ||
                    TeamHopperRoutes.Lost(chosen.HopperForecast) != (allowance < 3) ||
                    chosen.Members.Any(m => m.HpAfter <= 0) || chosen.Members.Sum(m => m.HpLost) != (allowance < 3 ? 0 : 3))
                    throw new InvalidOperationException($"Team hopper allowance={allowance}: chosen={chosen?.Won}, keep={chosen?.HopperRoutes?.Recovery?.Loss}, escape={chosen?.HopperRoutes?.Escape?.Loss}, forecast={chosen?.HopperForecast}");
                if (TeamAdviceSearch.Compare(chosen with { Members = chosen.Members.Select((m, i) => i == 0 ? m with { HpAfter = 0, HpLost = 0 } : m).ToArray() }, chosen) <= 0)
                    throw new InvalidOperationException("A lower survivor count beat the all-survivor route.");
                var disallowed = options with { PotionDirectives = [new(first.NetId, 0, "FLEX_POTION", SolverPotionDirective.Force)] };
                if (TeamSearchSession.RestrictRetained(chosen, root.Fingerprint, disallowed).HopperRoutes != null ||
                    TeamSearchSession.RestrictRetained(chosen, root.Fingerprint + "stale", options).HopperRoutes != null)
                    throw new InvalidOperationException("A stale root or invalidated survivor tier retained its prices.");
                _completedChecks.Add($"TeamHopper:allowance={allowance}:keep=3:escape=0:lost={allowance < 3}:allAlive");
            }
            var zero = TeamSearchOptions.Default with { HopperRecoveryHpAllowance = 0 };
            SetEnergy(first, 1);
            var freeRoot = TeamDecisionRoot.Capture(state);
            var freeCheck = TeamDecisionRoot.Capture(state);
            TeamSearchResult? free = null;
            await Task.Run(() => TeamSearchSession.RunAsync(freeRoot, freeCheck, null, profile, zero, null,
                result => free = result, () => { }, default));
            if (free is not { Won: true, HopperRoutes.Recovery.Loss: 0, HopperRoutes.Escape.Loss: 0 } ||
                TeamHopperRoutes.Lost(free.HopperForecast))
                throw new InvalidOperationException("Equal-cost free card recovery was not selected.");
            await ClearPlayerPilesAsync(first);
            var onlyEscape = TeamDecisionRoot.Capture(state);
            var onlyCheck = TeamDecisionRoot.Capture(state);
            TeamSearchResult? one = null;
            await Task.Run(() => TeamSearchSession.RunAsync(onlyEscape, onlyCheck, null, profile, zero, null,
                result => one = result, () => { }, default));
            if (one is not { Won: true, HopperRoutes.Escape.Loss: 0, HopperRoutes.Recovery: null } ||
                HopperCostText.Format(one.HopperRoutes.Recovery?.Loss, one.HopperRoutes.Escape.Loss)
                    ?.Contains(SolverText.Get("代价未知")) != true)
                throw new InvalidOperationException("A missing rescue route must show an unknown cost.");
            _completedChecks.Add("TeamHopper:zeroAllowance=freeRecovery:onlyEscape=unknownRecovery");
        }
        finally { SolverSettings.ApplyForTesting(settings); }
    }
}
