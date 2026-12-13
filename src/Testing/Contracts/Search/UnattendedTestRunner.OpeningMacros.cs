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
        await InjectCardAsync(combat, player, new() { CardId = "DEADLY_POISON", Pile = "Draw" });
        var enemy = combat.Enemies.Single();
        await CreatureCmd.SetMaxHp(enemy, 300);
        await CreatureCmd.SetCurrentHp(enemy, 300);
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
            Profile = SolverSearchProfile.Default with { MaxExpandedNodes = 3600, SoftTimeBudgetMilliseconds = 30000 },
        };
        var budget = new SearchLaneBudget(3600, 4, 1800, solo: true);
        var solvers = Enumerable.Range(0, 4).Select(i => new CombatBeamSolver(root.ForkForLane(), names,
            damage, policy with { LocalLane = budget[i], Ils = new(73) { Role = (IlsRole)i, LossFirst = true } },
            searchProfile: policy.Profile)).ToArray();
        await Task.Run(() => CombatBeamSolver.VerifyOpeningMacrosForTesting(solvers));
        if (ContinuationStamp.CaptureLive(combat) != live)
            throw new InvalidOperationException("Opening generation mutated live state.");
        _completedChecks.Add("OpeningMacros:T2Draw:T3ToT5:Engine:Guard:Tempo:Cycle:Relay:LocalReplay:ExternalReceipt:Mismatch:Distinct:Budget");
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
            int[] perTurn = new int[6];
            int[,] perLane = new int[6, 4];
            int[] families = new int[6];
            bool growth = false, fueled = false, choice = false, poison = false, reshuffled = false;
            SearchNode? relay = null;
            int relayLane = 0;
            var pool = solvers[3].TestOpeningPool;
            for (int pass = 0; pass < 80; pass++)
                for (int i = 0; i < 3; i++)
                {
                    int lane = 1 + (pass + i + 2) % 3;
                    var solver = solvers[lane];
                    var path = tracks[lane]!.Take(n => solver.BuildTrajectoryChildren(n), () => false);
                    if (path == null) continue;
                    var end = path[^1];
                    try
                    {
                        int turn = end.Turn;
                        if (!ReferenceEquals(path[0], roots[lane]) || turn is < 2 or > 5
                            || path.Count(n => n.Parent != null && n.Parent.Turn != n.Turn) != turn - 1
                            || turn == 2 && end.Snapshot.HandCount != 5 || !boards.Add(end.StateKey))
                            throw new InvalidOperationException("Seed is duplicate, unsettled or from another lane.");
                        if (pass == 0 && (turn != 2 || pool.Peek(OpeningFamily.Cycle)?.Actions[^1].Turn != 1))
                            throw new InvalidOperationException("T2 publication waited for later rounds.");
                        perLane[turn, lane]++;
                        perTurn[turn]++;
                        families[turn] |= 1 << (int)tracks[lane]!.LastFamily!.Value;
                        var replay = solver.Replay(end.Actions, validateSelections: true);
                        try
                        {
                            if (solver.CaptureDiagnosticContinuation(replay) != solver.CaptureDiagnosticContinuation(end.Snapshot))
                                throw new InvalidOperationException("The opening failed independent full replay.");
                        }
                        finally { replay.ReleaseSimulator(); }
                        growth |= end.Actions.Any(a => a.CardId == "INFLAME");
                        fueled |= end.Actions.Any(a => a.Kind == PlanActionKind.UsePotion);
                        choice |= end.Actions.Any(a => a.Choice != null);
                        poison |= end.Actions.Any(a => a.CardId == "DEADLY_POISON");
                        reshuffled |= end.Snapshot.ShufflesCrossed > 0;
                        if (turn == 5 && end.PotionCount == 0) (relay, relayLane) = (end, lane);
                    }
                    finally { end.Snapshot.ReleaseSimulator(); }
                }
            for (int turn = 2; turn <= 5; turn++)
            {
                int[] shares = [perLane[turn, 1], perLane[turn, 2], perLane[turn, 3]];
                if (shares.Max() - shares.Min() > 1 || perTurn[turn] is < 6 or > IlsOpeningPool.Capacity || families[turn] != 15)
                    throw new InvalidOperationException($"T{turn} dispatch {string.Join(',', shares)} families={families[turn]} {pool.Summary}");
            }
            if (!growth || !fueled || !choice || !poison || !reshuffled ||
                solvers[3]._run.Expanded > 448 || tracks[3]!.ProductionWork is <= 0 or > 16_000 ||
                solvers.Take(3).Any(s => s._run.Expanded != 0))
                throw new InvalidOperationException($"Opening coverage: {tracks[3]!.Summary}, " +
                    $"boards={boards.Count},growth={growth},potion={fueled},choice={choice},poison={poison},reshuffle={reshuffled}.");

            if (!pool.Extended || relay == null) throw new InvalidOperationException("Missing fifth-turn setup.");
            int parents = 0;
            var test = solvers[relayLane];
            var t5 = relay with { Snapshot = test.Replay(relay.Actions, validateSelections: true) };
            try
            {
                tracks[relayLane]!.Relay(t5, n =>
                {
                    parents++;
                    var children = test.BuildTrajectoryChildren(n);
                    n.Snapshot.ReleaseSimulator();
                    return children;
                }, () => parents >= 3);
                if (parents is < 1 or > 3 || t5.Snapshot.HasSimulator)
                    throw new InvalidOperationException("Tactical rollout ignored cancellation or held the original simulator.");
                tracks[relayLane]!.Relay(t5, _ => throw new InvalidOperationException("Reused rollout budget."), () => false);
            }
            finally { t5.Snapshot.ReleaseSimulator(); }

            var receipt = pool.Peek(OpeningFamily.Cycle);
            if (receipt is not { Family: OpeningFamily.Cycle } || receipt.Actions[^1].Turn != 3 ||
                !ReferenceEquals(receipt, pool.Peek(OpeningFamily.Cycle)))
                throw new InvalidOperationException("The external receipt must be non-consuming and bounded to T4.");
            bool observed = false;
            void Import(IlsOpeningPool.Seed supplied)
            {
                var options = solvers[1].OptionsForOpeningTest with
                {
                    TacticalSeed = supplied, TacticalPreference = OpeningFamily.Cycle,
                    OpeningObserver = (_, imported) => observed = ReferenceEquals(imported, receipt),
                };
                var track = new OpeningMacros(solvers[1], roots[1], options, Stopwatch.StartNew(), new(0), 0);
                for (int i = 0; i < 2; i++)
                {
                    var path = track.Take(_ => throw new InvalidOperationException("Expanded instead of importing."), () => false);
                    path?[^1].Snapshot.ReleaseSimulator();
                    if ((i == 0) != (path != null)) throw new InvalidOperationException("Replayed an external receipt twice.");
                }
            }
            Import(receipt);
            if (!observed) throw new InvalidOperationException("Missing seed acknowledgement.");
            observed = false;
            foreach (var wrong in new[] { receipt with { Stamp = new("wrong") }, receipt with { State = default },
                receipt with { Price = receipt.Price + 1 } })
            {
                try { Import(wrong); }
                catch (InvalidDataException) when (!observed) { continue; }
                throw new InvalidOperationException("Accepted a mismatched tactical seed.");
            }
        }
        finally { foreach (var rootNode in roots) rootNode.Snapshot.ReleaseSimulator(); }
    }

    private IlsOpeningPool TestOpeningPool => policy.LocalLane!.OpeningPool!;
    private IlsOptions OptionsForOpeningTest => policy.Ils!;
}
