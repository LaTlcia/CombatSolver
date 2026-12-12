using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    // OfflineSearchHarness SOLO-POLICY-WIDENING. The deck is deliberately
    // broader than the first two quotas. All options must return on revisits.
    private async Task AssertPolicyExpansionAsync(CombatState combat)
    {
        var player = combat.Players.Single();
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        foreach (var id in new[] { "HEADBUTT", "INFLAME", "DEFEND_IRONCLAD", "BLOODLETTING",
            "EXPERTISE", "BATTLE_TRANCE", "DOUBLE_ENERGY", "OFFERING", "QUASAR", "RAGE" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand" });
        foreach (var id in new[] { "INFLAME", "DEFEND_IRONCLAD" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Discard" });
        InjectPotionForTest(player, "ENERGY_POTION");
        InjectPotionForTest(player, "FLEX_POTION");
        SetEnergy(player, 4);
        SetStars(player, 4);
        var root = CombatRootSnapshot.Capture(combat);
        var names = SolverDisplayNames.Capture(combat);
        var policy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), combat, false, null) with
        {
            PotionPolicy = SolverPotionPolicy.Smart,
            PotionStrategy = new(SolverPotionPolicy.Smart, []),
        };
        var damage = BattleDamageTracker.Observe(combat);
        await Task.Run(() => new CombatBeamSolver(root, names, damage, policy, CancellationToken.None)
            .VerifyPolicyExpansionForTesting());
        if (ContinuationStamp.CaptureLive(combat) != root.ContinuationStamp)
            throw new InvalidOperationException("Policy probes changed the captured root.");
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var id in new[] { "PHOTON_CUT", "DEFEND_IRONCLAD", "INFLAME" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand" });
        await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), 1);
        SetEnergy(player, 4);
        SetStars(player, 4);
        var lethal = CombatRootSnapshot.Capture(combat);
        var lethalNames = SolverDisplayNames.Capture(combat);
        await Task.Run(() => new CombatBeamSolver(lethal, lethalNames, damage, policy, CancellationToken.None)
            .VerifyTerminalSelectionForTesting());
        _completedChecks.Add("Policy:RescueExploreWiden:ConserveFullPrior:Protected:Monotone:Complete:Reveals:NoPotion:Replay:TerminalHand");
    }
}

internal sealed partial class CombatBeamSolver
{
    internal void VerifyTerminalSelectionForTesting()
    {
        var seed = CreateOpeningSearchSeed(Replay([]));
        var children = BuildTrajectoryChildren(seed);
        try
        {
            var win = children.Single(c => c.Action?.CardId == "PHOTON_CUT");
            if (!IsSimulatedVictory(win) || win.Action!.Choice != null || win.Action.NestedChoices is { Count: > 0 })
                throw new InvalidOperationException("A lethal hit must finish before FromHand.");
            var replayed = Replay([win.Action], validateSelections: true);
            try { AssertIncrementalEquivalent(win.Action, [win.Action], win.Snapshot, replayed); }
            finally { replayed.ReleaseSimulator(); }
        }
        finally
        {
            ReleaseDroppedSnapshots(children, []);
            seed.Snapshot.ReleaseSimulator();
        }
    }

    internal void VerifyPolicyExpansionForTesting()
    {
        var seed = CreateOpeningSearchSeed(Replay([]));
        var reference = BuildTrajectoryChildren(seed);
        var expected = reference.Select(c => c.StateKey).ToArray();
        var options = new IlsOptions(0);
        try
        {
            if (PolicyExpansion.For(options) != null ||
                PolicyExpansion.For(options with { Role = IlsRole.Rescue, Features = IlsFeatures.Widen }) != null)
                throw new InvalidOperationException("Policy enabled on the primary lane or without the policy flag.");
            CheckFirstVisit(options with { Role = IlsRole.Conserve }, partial: false);
            CheckFirstVisit(options with { Role = IlsRole.Explore, Features = IlsFeatures.Policy }, partial: false);
            CheckFirstVisit(options with { Role = IlsRole.Explore }, partial: true);
            var prior = _run.Policy = PolicyExpansion.For(options with { Role = IlsRole.Rescue })
                ?? throw new InvalidOperationException("Rescue lost its action prior.");
            HashSet<StateFingerprint> previous = [];
            for (int visit = 0; visit < 4; visit++)
            {
                var sample = BuildIlsChildren(seed, seed);
                try
                {
                    var current = sample.Select(c => c.StateKey).ToHashSet();
                    if (!previous.IsSubsetOf(current) || !current.IsSubsetOf(expected)
                        || !sample.Any(c => c.Action?.Kind == PlanActionKind.EndTurn)
                        || !sample.Any(c => c.Action?.CardId == "INFLAME")
                        || sample.Count(c => c.Action?.CardId == "HEADBUTT") != 2
                        || seed.Snapshot.ProjectedPlayerHp < seed.Snapshot.PlayerHp &&
                            !sample.Any(c => c.Action?.CardId == "DEFEND_IRONCLAD"))
                        throw new InvalidOperationException($"Policy dropped a protected move at visit {visit}.");
                    previous = current;
                    if (visit == 0 && (!prior.Partial || sample.Count == reference.Count))
                        throw new InvalidOperationException("Policy performed no pre-fork deferral.");
                    if (visit < 3) continue;
                    if (prior.Partial || !sample.Select(c => c.StateKey).SequenceEqual(expected))
                        throw new InvalidOperationException("Widened actions differ from exhaustive expansion.");
                    foreach (var id in new[] { "HEADBUTT", "QUASAR" })
                    {
                        var branches = sample.Where(c => c.Action?.CardId == id && c.Action.Choice != null).ToArray();
                        if (branches.Length < 2 || branches.Any(c => !float.IsFinite(c.Snapshot.ActionPrior))
                            || branches.All(c => c.Snapshot.ActionPrior == 0))
                            throw new InvalidOperationException($"Missing revealed priors for {id} ({branches.Length}).");
                        foreach (var branch in branches)
                        {
                            var replayed = Replay([branch.Action!], validateSelections: true);
                            try { AssertIncrementalEquivalent(branch.Action!, [branch.Action!], branch.Snapshot, replayed); }
                            finally { replayed.ReleaseSimulator(); }
                        }
                    }
                }
                finally { ReleaseDroppedSnapshots(sample, []); }
            }
            var zero = BuildIlsChildren(seed, seed, allowOptionalPotions: false);
            try
            {
                if (prior.Partial || !zero.Select(c => c.StateKey).SequenceEqual(
                    reference.Where(c => c.Action!.Kind != PlanActionKind.UsePotion).Select(c => c.StateKey)))
                    throw new InvalidOperationException("Dedicated no-potion probe was sampled.");
            }
            finally { ReleaseDroppedSnapshots(zero, []); }
        }
        finally
        {
            _run.Policy = null;
            ReleaseDroppedSnapshots(reference, []);
            seed.Snapshot.ReleaseSimulator();
        }

        void CheckFirstVisit(IlsOptions settings, bool partial)
        {
            var policy = _run.Policy = PolicyExpansion.For(settings)
                ?? throw new InvalidOperationException($"Missing prior for {settings.Role}.");
            var sample = BuildIlsChildren(seed, seed);
            try
            {
                if (policy.Partial != partial || (partial ? sample.Count >= expected.Length
                    : !sample.Select(c => c.StateKey).SequenceEqual(expected)))
                    throw new InvalidOperationException($"Wrong first-visit width for {settings.Role}.");
                if (!sample.Any(c => c.Action?.Kind == PlanActionKind.PlayCard && c.Snapshot.ActionPrior != 0)
                    || !partial && !sample.Any(c => c.Action?.Kind == PlanActionKind.UsePotion && c.Snapshot.ActionPrior != 0))
                    throw new InvalidOperationException($"Missing action scores for {settings.Role}.");
            }
            finally { ReleaseDroppedSnapshots(sample, []); }
        }
    }
}
