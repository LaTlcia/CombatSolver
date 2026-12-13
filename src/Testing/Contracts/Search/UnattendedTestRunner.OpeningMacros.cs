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
        var workerPolicy = policy with
        {
            Profile = policy.Profile with { SoftTimeBudgetMilliseconds = 2000 },
            Ils = new(73) { Role = IlsRole.Conserve, LossFirst = true, TacticalPreference = OpeningFamily.Cycle }
        };
        var worker = new CombatBeamSolver(root.ForkForLane(), names, damage, workerPolicy, searchProfile: workerPolicy.Profile);
        await Task.Run(() => CombatBeamSolver.VerifyOpeningMacrosForTesting(solvers, worker));
        if (ContinuationStamp.CaptureLive(combat) != live)
            throw new InvalidOperationException("Opening generation mutated live state.");
        _completedChecks.Add("OpeningMacros:T2Draw:T3ToT5:Engine:Guard:Tempo:Cycle:Relay:LocalReplay:ExternalReceipt:Mismatch:Distinct:Budget:PressureBands:Conversion:RestartLedger:ShortCycle:WorkerRelay:ShortGuard");
    }
}

internal sealed partial class CombatBeamSolver
{
    internal static void VerifyOpeningMacrosForTesting(CombatBeamSolver[] solvers, CombatBeamSolver worker)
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
            OpeningMacros.CheckPressureSeats(roots[0]);
            OpeningMacros.CheckTightOpening(worker);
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
                        if (pass == 0 && i == 0)
                        {
                            var firstReceipt = pool.Peek(OpeningFamily.Cycle)!;
                            worker.CheckWorkerRelay(firstReceipt);
                            var isolated = new IlsOpeningPool(3, privateSetup: true);
                            var layer = Enumerable.Range(0, IlsOpeningPool.Capacity)
                                .Select(slot => firstReceipt with { Family = (OpeningFamily)(slot % 4) }).ToArray();
                            isolated.Publish(2, layer, layer.Length, layer.Length, 1, 0, 0);
                            foreach (var family in Enum.GetValues<OpeningFamily>())
                                foreach (var expected in layer.Where(s => s.Family == family))
                                    if (!ReferenceEquals(isolated.Take(family, 3), expected))
                                        throw new InvalidOperationException("A private opening was reserved for an absent consumer.");
                            if (isolated.Take(OpeningFamily.Cycle, 3) != null)
                                throw new InvalidOperationException("Private opening consumed twice.");
                        }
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
            // Independent claims neither inherit normal ILS visits nor share
            // mutable nodes. Check each layer against a fresh solver's replay.
            var claimed = new HashSet<StateFingerprint>();
            for (int pass = 0; pass < 3; pass++)
            {
                var seed = pool.TakeRestart(pass, (OpeningFamily)pass)
                    ?? throw new InvalidOperationException("A consumed opening was lost to independent restarts.");
                if (!claimed.Add(seed.State) || seed.Actions[^1].Turn != pass + 1)
                    throw new InvalidOperationException("Duplicate or misplaced restart.");
                var fresh = solvers[0];
                var point = fresh.ApplyFixedPrefix(CreateOpeningSearchSeed(fresh.Replay([])), seed.Actions, true)!;
                try
                {
                    fresh.CheckRestartPrefix([point], seed);
                    try { fresh.CheckRestartPrefix([point], seed with { Price = seed.Price + 1 }); }
                    catch (InvalidOperationException) { continue; }
                    throw new InvalidOperationException("Restart accepted a changed resource ledger.");
                }
                finally { point.Snapshot.ReleaseSimulator(); }
            }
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

    private void CheckWorkerRelay(IlsOpeningPool.Seed seed)
    {
        var root = CreateOpeningSearchSeed(Replay([]));
        try
        {
            foreach (var mode in new[] { OpeningFamily.Tempo, OpeningFamily.Cycle })
            {
                var options = OptionsForOpeningTest with
                {
                    TacticalSeed = seed, TacticalPreference = mode,
                    Role = mode == OpeningFamily.Cycle ? IlsRole.Conserve : IlsRole.Rescue
                };
                var track = CreateOpeningMacros([root], options, Stopwatch.StartNew())!;
                var endpoint = track.Take(_ => throw new InvalidOperationException("Rebuilt external start."), () => false)![^1];
                endpoint.Snapshot.ReleaseSimulator();
                int visited = 0;
                track.RelayImported(n =>
                {
                    if (!n.Snapshot.HasSimulator || visited == 0 && n.StateKey != seed.State)
                        throw new InvalidOperationException("Imported relay lost its verified anchor.");
                    visited++;
                    return BuildTrajectoryChildren(n, allowOptionalPotions: false);
                }, () => visited >= 2);
                if (mode == OpeningFamily.Cycle ? visited is < 1 or > 2 : visited != 0)
                    throw new InvalidOperationException($"Worker relay mismatch: {mode} visited={visited}.");
                if (endpoint.Snapshot.HasSimulator)
                    throw new InvalidOperationException("Imported relay retained the endpoint.");
                track.RelayImported(_ => throw new InvalidOperationException("Repeated the same relay."), () => false);
            }
        }
        finally { root.Snapshot.ReleaseSimulator(); }
    }

    private sealed partial class OpeningMacros
    {
        internal static void CheckTightOpening(CombatBeamSolver solver)
        {
            // Freeze the clock and inject an ordinary (no extended horizon)
            // layer. The guard seat may restrict edges only after the root.
            var root = CreateOpeningSearchSeed(solver.Replay([]));
            var options = solver.OptionsForOpeningTest with { Role = IlsRole.Explore, TacticalPreference = null };
            var track = new OpeningMacros(solver, root, options, new Stopwatch(), new IlsOpeningPool(3), 3)
                { _starts = [new(root)], _horizon = 3 };
            int full = 0, guard = 0;
            bool rootPotion = false;
            try
            {
                track.ProduceLayer(n =>
                {
                    var batch = solver.BuildTrajectoryChildren(n);
                    if (n.ActionCount == 0) rootPotion = batch.Exists(c => c.Action?.Kind == PlanActionKind.UsePotion);
                    if (n.ActionCount == 1) full++;
                    return batch;
                }, () => false, (n, optional) =>
                {
                    if (optional || n.ActionCount == 0)
                        throw new InvalidOperationException("Limited the wrong opening branch.");
                    if (n.ActionCount == 1) guard++;
                    return solver.BuildTrajectoryChildren(n, allowOptionalPotions: false);
                });
                if (!rootPotion || full != 2 || guard != 1 || track.Pool.Peek(OpeningFamily.Guard) == null)
                    throw new InvalidOperationException($"Short guard quota failed: {rootPotion}/{full}/{guard}.");
            }
            finally { root.Snapshot.ReleaseSimulator(); }
        }

        internal static void CheckPressureSeats(SearchNode example)
        {
            var shortList = SelectOpeningLines(Enumerable.Range(0, 4)
                .Select(i => new OpeningLine(example with { StateKey = new((ulong)i, 1) }, Cycle: i)).ToList(),
                width: 3, extended: true);
            if (!shortList.Select(l => l.Family).SequenceEqual([OpeningFamily.Engine, OpeningFamily.Guard, OpeningFamily.Cycle]))
                throw new InvalidOperationException("Narrow opening lost the cycle slot.");
            var layer = new PressureLayer(4);
            for (int i = 0; i < 20; i++)
            {
                var node = example with { StateKey = new((ulong)i, 0) };
                var band = i < 3 ? (PressureBand)i : PressureBand.Safe;
                var shape = new PressureShape(20, 50 - i, 0, 0, 0, 9, 3, i == 0 ? 1 : 0, band);
                layer.Add(new(node, shape, 100 * i));
            }
            var selected = layer.Select();
            if (selected.Count != 4 || selected.Select(p => p.Position.Shape.Band).Distinct().Count() != 3 ||
                !selected.Any(p => p.Position.Shape.Conversion != 0 && p.Family == OpeningFamily.Cycle))
                throw new InvalidOperationException("Pressure selection lost a band or the only conversion.");
        }
    }
}
