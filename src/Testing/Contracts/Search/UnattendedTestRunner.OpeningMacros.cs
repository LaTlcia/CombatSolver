using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertOpeningMacrosAsync(CombatState combat, Player player)
    {
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        InjectPotionForTest(player, "ENERGY_POTION");
        foreach (var card in new[] { "INFLAME", "DEFEND_IRONCLAD", "BASH", "SECRET_WEAPON" })
            await InjectCardAsync(combat, player, new() { CardId = card, Pile = "Hand" });
        foreach (var card in new[] { "IRON_WAVE", "STRIKE_IRONCLAD", "DEFEND_IRONCLAD" })
            await InjectCardAsync(combat, player, new() { CardId = card, Pile = "Draw", Count = 3 });
        await CreatureCmd.SetCurrentHp(player.Creature, player.Creature.MaxHp);
        SetEnergy(player, 2);
        var live = ContinuationStamp.CaptureLive(combat);
        var root = CombatRootSnapshot.Capture(combat);
        var names = SolverDisplayNames.Capture(combat);
        var damage = BattleDamageTracker.Observe(combat);
        var policy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), combat, false, null) with
        {
            PotionPolicy = SolverPotionPolicy.Smart,
            PotionStrategy = new(SolverPotionPolicy.Smart, []),
            Profile = SolverSearchProfile.Default with { MaxExpandedNodes = 600, SoftTimeBudgetMilliseconds = 30000 },
        };
        var budget = new SearchLaneBudget(600, 4, 300, solo: true);
        var solvers = Enumerable.Range(0, 4).Select(i => new CombatBeamSolver(root.ForkForLane(), names,
            damage, policy with { LocalLane = budget[i], Ils = new(73) { Role = (IlsRole)i, LossFirst = true } },
            searchProfile: policy.Profile)).ToArray();
        await Task.Run(() => CombatBeamSolver.VerifyOpeningMacrosForTesting(solvers));
        if (ContinuationStamp.CaptureLive(combat) != live)
            throw new InvalidOperationException("Opening generation mutated live state.");
        _completedChecks.Add("OpeningMacros:T2Draw:Engine:Guard:Control:LocalReplay:Distinct:Budget");
    }
}

internal sealed partial class CombatBeamSolver
{
    internal static void VerifyOpeningMacrosForTesting(CombatBeamSolver[] solvers)
    {
        using var isolation = SimulationNotificationIsolation.Enter(frozenLane: true);
        var roots = solvers.Select(s => CreateOpeningSearchSeed(s.Replay([]))).ToArray();
        var tracks = solvers.Select((s, i) =>
            s.CreateOpeningMacros([roots[i]], s.OptionsForOpeningTest, Stopwatch.StartNew())).ToArray();
        try
        {
            if (tracks[0] != null || tracks.Skip(1).Any(t => t == null))
                throw new InvalidOperationException("An opening producer displaced lane zero or lost a helper.");
            HashSet<StateFingerprint> boards = [];
            int[] perLane = new int[4];
            bool growth = false, fueled = false, choice = false;
            for (int pass = 0; pass < 24; pass++)
                for (int i = 0; i < 3; i++)
                {
                    int lane = 1 + (pass + i + 2) % 3;
                    var solver = solvers[lane];
                    var path = tracks[lane]!.Take(n => solver.BuildTrajectoryChildren(n), () => false);
                    if (path == null) continue;
                    perLane[lane]++;
                    var t2 = path[^1];
                    try
                    {
                        if (!ReferenceEquals(path[0], roots[lane]) || path.Take(path.Count - 1).Any(n => n.Turn != 1)
                            || t2.Turn != 2 || t2.Snapshot.HandCount != 5 || !boards.Add(t2.StateKey))
                            throw new InvalidOperationException("Seed is duplicate, unsettled or from another lane.");
                        var replay = solver.Replay(t2.Actions);
                        try
                        {
                            if (solver.CaptureDiagnosticContinuation(replay) != solver.CaptureDiagnosticContinuation(t2.Snapshot))
                                throw new InvalidOperationException("The opening failed independent full replay.");
                        }
                        finally { replay.ReleaseSimulator(); }
                        growth |= t2.Actions.Any(a => a.CardId == "INFLAME");
                        fueled |= t2.Actions.Any(a => a.Kind == PlanActionKind.UsePotion);
                        choice |= t2.Actions.Any(a => a.Choice != null);
                    }
                    finally { t2.Snapshot.ReleaseSimulator(); }
                }
            if (perLane.Skip(1).Max() - perLane.Skip(1).Min() > 1)
                throw new InvalidOperationException($"Unbalanced opening distribution: {string.Join(',', perLane)}");
            if (boards.Count is < 8 or > IlsOpeningPool.Capacity || !growth || !fueled || !choice ||
                solvers[3]._run.Expanded > 100 || solvers.Take(3).Any(s => s._run.Expanded != 0))
                throw new InvalidOperationException($"Opening coverage: {tracks[3]!.Summary}, " +
                    $"boards={boards.Count},growth={growth},potion={fueled},choice={choice}.");
        }
        finally { foreach (var rootNode in roots) rootNode.Snapshot.ReleaseSimulator(); }
    }

    private IlsOptions OptionsForOpeningTest => policy.Ils!;
}
