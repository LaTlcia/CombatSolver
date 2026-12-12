using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertIlsTurnCacheAsync(CombatState combat, Player player)
    {
        await ClearOrderedEffectFixtureAsync(combat, player);
        await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), 12);
        await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Hand" });
        for (int i = 0; i < 2; ++i)
            await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Draw" });
        SetEnergy(player, 3);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        InjectPotionForTest(player, "ENERGY_POTION");
        var root = CombatRootSnapshot.Capture(combat);
        var names = SolverDisplayNames.Capture(combat);
        var policy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), combat, false, null) with
        {
            PotionPolicy = SolverPotionPolicy.Smart,
            PotionStrategy = new(SolverPotionPolicy.Smart, []),
            Ils = new IlsOptions(17) { LossFirst = true },
            VerifyIncrementalSearch = false,
        };
        var damage = BattleDamageTracker.Observe(combat);
        await Task.Run(() => new CombatBeamSolver(root, names, damage, policy, CancellationToken.None)
            .VerifyIlsTurnCacheForTesting());
        _completedChecks.Add("IlsTurnCache:commuting-prefix:all-edges-replayed:collision:physical-card:power-remap:rng:ledger:nearest-cut:lru");
    }
}

internal sealed partial class CombatBeamSolver
{
    private void VerifyIlsTurnCollision(IlsTurnCache cache, SearchNode position,
        Action<CombatPredictionSimulator> mutate, string field)
    {
        var snapshot = Replay(position.Actions, validateSelections: true);
        try
        {
            if (snapshot.StateKey != position.StateKey)
                throw new InvalidOperationException("Invalid boundary collision control.");
            // Deliberately keep the original hash after a single semantic change.
            mutate(snapshot.Simulator);
            if (cache.Reuse(this, position, position with { Snapshot = snapshot }, true) != null)
                throw new InvalidOperationException($"Boundary hash collision admitted {field}.");
        }
        finally { snapshot.ReleaseSimulator(); }
    }

    internal void VerifyIlsTurnCacheForTesting()
    {
        BeginIlsTurnCache();
        var cache = _run.TurnCache ?? throw new InvalidOperationException("Missing ILS turn cache.");
        var first = ReachBoundary(potionFirst: true);
        var second = ReachBoundary(potionFirst: false);
        try
        {
            if (first.StateKey != second.StateKey || first.IsTerminal || second.Turn != first.Turn)
                throw new InvalidOperationException("Expected equivalent live positions after commuting moves.");
            var source = first.Snapshot.Simulator.Fork();
            var shadow = (SimulatedCombatState)source.State.CombatState;
            shadow.AddPowerInstance<DarkEmbracePower>(_player.Creature, 1, _player.Creature);
            PowerLifecycleSupport.ResolvePowerAmountChanges(source, shadow);
            var fork = source.Fork();
            if (SimulatedCombatState.TurnBoundaryDifference(source, fork, _player) is { } mismatch)
                throw new InvalidOperationException($"Remapped listener mismatch: {mismatch}.");
            var added = ((SimulatedCombatState)fork.State.CombatState).EffectivePowers().OfType<DarkEmbracePower>().Single();
            added._target = root.Enemies[0];
            if (SimulatedCombatState.TurnBoundaryDifference(source, fork, _player) != "power_binding")
                throw new InvalidOperationException("Remapped listener lost the active Power target.");
            var ordinary = BuildIlsChildren(first, first);
            var controlActions = ordinary.Select(child => child.Actions).ToArray();
            ReleaseDroppedSnapshots(ordinary, []);
            first.Snapshot.ReleaseSimulator();
            int transitions = _run.TransitionCount;
            var reused = BuildIlsChildren(second, second);
            if (cache.Hits != 1 || cache.Permutations != 1 || cache.Lookups != 2 || _run.TransitionCount != transitions
                || ordinary.Count != reused.Count || !reused.Any(IsSimulatedVictory)
                || reused.Any(child => child.Snapshot.HasSimulator))
                throw new InvalidOperationException($"Boundary did not reuse legal successors: {cache.Summary}.");
            second.Snapshot.ReleaseSimulator();
            for (int i = 0; i < reused.Count; ++i)
            {
                var child = reused[i];
                if (!ReferenceEquals(child.Parent, second) || !SameIlsMove(child.Action, controlActions[i][^1])
                    || child.Actions[0].Kind != PlanActionKind.PlayCard || child.Actions[1].Kind != PlanActionKind.UsePotion
                    || child.StateKey != ordinary[i].StateKey || child.Score != ordinary[i].Score)
                    throw new InvalidOperationException("TT lost prefix, ordering or child policy.");
                var branch = RefreshReleasedFallback(child);
                var replayed = Replay(child.Actions, validateSelections: true);
                try { AssertIncrementalEquivalent(child.Action!, child.Actions, branch.Snapshot, replayed); }
                finally { branch.Snapshot.ReleaseSimulator(); replayed.ReleaseSimulator(); }
            }
            if (cache.Restores != reused.Count || cache.Skipped != second.ActionCount * reused.Count
                || cache.Replayed != reused.Count)
                throw new InvalidOperationException("ILS did not restore the nearest frozen turn.");
            VerifyIlsTurnCollision(cache, second, sim => sim.Rng.Niche.NextFloat(), "RNG");
            VerifyIlsTurnCollision(cache, second, sim => ++sim.State.GetCreature(_player.Creature).CurrentHp, "HP");
            VerifyIlsTurnCollision(cache, second, sim =>
            {
                var hand = sim.State.GetPlayerCombatState(_player).Hand;
                var card = hand.Cards[0];
                hand.Remove(card);
                hand.Add(card);
            }, "physical order");
            VerifyIlsTurnCollision(cache, second, sim =>
                ((SimulatedCombatState)sim.State.CombatState).SetMonsterInt(root.Enemies[0], "boundary-counter", 7), "AI");
            if (cache.Reuse(this, second, second with { PotionStrategicCost = first.PotionStrategicCost + 1 }, true) != null
                || cache.Reuse(this, second, second, false) != null)
                throw new InvalidOperationException("TT reused a different resource policy.");

            var restored = RefreshReleasedFallback(second);
            try
            {
                for (int i = 0; i < IlsTurnCache.MaxCheckpoints + 1; ++i)
                {
                    var copy = restored with { Snapshot = restored.Snapshot.CopyForCheckpoint() };
                    cache.RememberCut(copy, copy);
                    copy.Snapshot.ReleaseSimulator();
                }
                if (cache.Restore(this, second) != null || cache.PeakGraphs > IlsTurnCache.MaxTurnGraphs + IlsTurnCache.MaxCheckpoints)
                    throw new InvalidOperationException("Checkpoint eviction failed.");
            }
            finally { restored.Snapshot.ReleaseSimulator(); }
        }
        finally
        {
            first.Snapshot.ReleaseSimulator();
            second.Snapshot.ReleaseSimulator();
            EndIlsTurnCache();
        }

        SearchNode ReachBoundary(bool potionFirst)
        {
            var s = Replay([]);
            SearchNode node = new(null, 0, 0, 0, s.Turn, SearchRouteTraits.None, 0, s.Score, s.StateKey,
                s.HasRisk, s.BoundaryReason, false, null, s, CombatProgressState.Capture(s));
            Step(potionFirst ? PlanActionKind.UsePotion : PlanActionKind.PlayCard);
            Step(potionFirst ? PlanActionKind.PlayCard : PlanActionKind.UsePotion);
            Step(PlanActionKind.EndTurn);
            return node;

            void Step(PlanActionKind kind)
            {
                var children = BuildTrajectoryChildren(node);
                var selected = children.First(child => child.Action?.Kind == kind);
                ReleaseDroppedSnapshots(children, [selected]);
                node.Snapshot.ReleaseSimulator();
                node = selected;
            }
        }
    }
}
