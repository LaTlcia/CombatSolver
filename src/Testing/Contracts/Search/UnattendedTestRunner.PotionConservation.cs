using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertPotionConservationAsync(CombatState combat, Player player)
    {
        await ClearOrderedEffectFixtureAsync(combat, player);
        await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Hand" });
        await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Draw" });
        SetEnergy(player, 3);
        foreach (var (potion, forced, neededForKill, expectOmission) in new[] {
            ("FLEX_POTION", false, false, true), ("ENERGY_POTION", false, false, true),
            ("FRUIT_JUICE", false, false, false), ("FLEX_POTION", true, false, false),
            ("FLEX_POTION", false, true, false)
        })
        {
            await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), neededForKill ? 17 : 12);
            foreach (var item in player.Potions.ToArray()) item.Discard();
            InjectPotionForTest(player, potion);
            var root = CombatRootSnapshot.Capture(combat);
            var names = SolverDisplayNames.Capture(combat);
            var policy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), combat, false, null) with
            {
                PotionPolicy = SolverPotionPolicy.Smart,
                PotionStrategy = new(SolverPotionPolicy.Smart, forced ? [new(0, potion, SolverPotionDirective.Force)] : []),
            };
            var damage = BattleDamageTracker.Observe(combat);
            await Task.Run(() => new CombatBeamSolver(root, names, damage, policy, CancellationToken.None)
                .VerifyPotionConservationForTesting(potion, neededForKill, expectOmission));
            _completedChecks.Add($"PotionConservation:{potion}:forced={forced}:neededForKill={neededForKill}:omitted={expectOmission}");
        }
    }
    private async Task AssertTeamPotionConservationAsync(CombatState combat)
    {
        var player = combat.Players.Last();
        foreach (var p in combat.Players)
        {
            foreach (var item in p.Potions.ToArray()) item.Discard();
            await CreatureCmd.SetCurrentHp(p.Creature, p.Creature.MaxHp);
            SetEnergy(p, 3);
        }
        await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), 1);
        foreach (var (potion, forced, shouldKeep) in new[] {
            ("BLOOD_POTION", false, true), ("FRUIT_JUICE", false, false), ("BLOOD_POTION", true, false)
        })
        {
            foreach (var item in player.Potions.ToArray()) item.Discard();
            InjectPotionForTest(player, potion);
            var root = TeamDecisionRoot.Capture(combat);
            var options = TeamSearchOptions.Default with
            {
                PotionDirectives = forced ? [new(player.NetId, 0, potion, SolverPotionDirective.Force)] : [],
            };
            await Task.Run(() => TeamPotionSearch.VerifySmartPotionOmission(root, options, player.NetId, potion, shouldKeep));
            _completedChecks.Add($"TeamPotionConservation:{potion}:forced={forced}:omitted={shouldKeep}");
        }
    }

}

internal sealed partial class CombatBeamSolver
{
    internal void VerifyPotionConservationForTesting(string potion, bool neededForKill, bool expected)
    {
        var snapshot = Replay([]);
        SearchNode node = new(null, 0, 0, 0, snapshot.Turn, SearchRouteTraits.None, 0, snapshot.Score, snapshot.StateKey,
            snapshot.HasRisk, snapshot.BoundaryReason, false, null, snapshot, CombatProgressState.Capture(snapshot));
        try
        {
            Step(PlanActionKind.PlayCard);
            if (!neededForKill) Step(PlanActionKind.UsePotion);
            Step(PlanActionKind.EndTurn);
            if (neededForKill) Step(PlanActionKind.UsePotion);
            Step(PlanActionKind.PlayCard);
            if (!IsSimulatedVictory(node)) throw new InvalidOperationException($"Nonwinning control for {potion}");
            int trials = 8;
            if (TryConserveSmartPotion(node, () => true, ref trials) != null || trials != 8)
                throw new InvalidOperationException("Expired search performed an omission trial");
            var kept = TryConserveSmartPotion(node, () => false, ref trials);
            try
            {
                if ((kept != null) != expected || kept != null && (!IsSimulatedVictory(kept) || kept.PotionCount != 0 ||
                    kept.Snapshot.CumulativePlayerHpLost != node.Snapshot.CumulativePlayerHpLost || kept.Turn != node.Turn))
                    throw new InvalidOperationException($"Wrong omission decision for {potion}, expected {expected}");
            }
            finally { kept?.Snapshot.ReleaseSimulator(); }
        }
        finally { node.Snapshot.ReleaseSimulator(); }

        void Step(PlanActionKind kind)
        {
            var children = BuildTrajectoryChildren(node);
            var chosen = children.FirstOrDefault(n => n.Action?.Kind == kind &&
                (kind != PlanActionKind.PlayCard || n.Action.CardId == "STRIKE_IRONCLAD"));
            ReleaseDroppedSnapshots(children, chosen == null ? [] : [chosen]);
            if (chosen == null) throw new InvalidOperationException($"Fixture missing {kind} for {potion}");
            node.Snapshot.ReleaseSimulator();
            node = chosen;
        }
    }
}

internal static partial class TeamPotionSearch
{
    internal static void VerifySmartPotionOmission(TeamDecisionRoot root, TeamSearchOptions options, ulong actor,
        string potion, bool shouldKeep)
    {
        var state = root.NativeRoot!.ForSearch(options, null);
        var drink = state.Successors(default).First(x => x.Action.Kind == "Potion" && x.Action.ActorId == actor &&
            x.Action.ItemId == potion);
        var hit = drink.Branch.Successors(default).First(x => x.Action.Kind == "Card" && x.Branch.Won);
        var first = new Step(state, [], 0, state.Members());
        var baseline = RestoreWinningRoute(root, first, [drink.Action, hit.Action], default)
            ?? throw new InvalidOperationException("No team victory baseline");
        int work = 0, trials = 8;
        var candidate = TryConserveTeamPotion(root, baseline, options, 10, ref work, ref trials, default);
        if ((candidate != null) != shouldKeep || candidate != null &&
            (!candidate[^1].State.Won || candidate[^1].Potions != 0 || candidate[^1].Loss != baseline[^1].Loss))
            throw new InvalidOperationException($"Wrong team omission decision for {potion}, expected {shouldKeep}");
        if (!shouldKeep) return;
        var normal = Search(root, 1, TimeSpan.FromSeconds(3), default, null, 17, options, [drink.Action, hit.Action], 1);
        if (!normal.Won || normal.Actions.Any(a => a.Kind == "Potion") || !normal.Actions.Any(a => a.ActorId == hit.Action.ActorId))
            throw new InvalidOperationException("Team normal entry did not publish the cheaper audited route");
    }
}
