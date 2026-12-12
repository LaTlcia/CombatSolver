using System.Diagnostics;
using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    // TEAM-POTION-JOINT-LANES uses the same two seats as the two-turn oracle.
    // Fixed work checks quality and accounting; elapsed-time runs measure throughput.
    private async Task AssertTeamLanesAsync(CombatState combat)
    {
        if (Environment.ProcessorCount < 4) throw new InvalidOperationException("Four CPU slots required.");
        await AssertLaneQuotasAsync();
        _completedChecks.Add("LaneQuota:primaryFloor:weightedGrants:decay:refund:concurrentCeiling:soloSlices:lateTakeover");
        combat.Enemies.Single().SetCurrentHpInternal(26);
        var root = TeamDecisionRoot.Capture(combat);
        var oracle = TeamOpeningOracle(root, phaseLimit: 2, victoryOnly: true);
        var check = root.ForkForVerification();
        if (TeamLocalPortfolio.Capacity(root, 1024, 4) != 4 || TeamLocalPortfolio.Capacity(root, 127, 4) != 1 ||
            ReferenceEquals(check.NativeRoot?.Simulator, root.NativeRoot?.Simulator))
            throw new InvalidOperationException("Lane admission or replay isolation failed.");
        var settings = SolverSettings.Current;
        int replays = 0, starts = 0, cuts = 0;
        try
        {
            var original = await Run(1, 1024, 5000, 17);
            if (!TeamSearchSession.CheckCandidate(check, original.Plan, default, out _) ||
                TeamSearchSession.CheckCandidate(check, original.Plan with { TurnsAdvanced = 99 }, default, out _) ||
                TeamSearchSession.CheckCandidate(check, original.Plan with { EffectiveEnemyHp = 99 }, default, out _) ||
                TeamSearchSession.CheckCandidate(check, original.Plan with
                {
                    Members = [original.Plan.Members[0] with { DirectKillHpLost = 99 }, original.Plan.Members[1]]
                }, default, out _))
                throw new InvalidOperationException("Replay accepted an incorrect rank or direct kill cost.");
            foreach (int count in new[] { 2, 4 })
            {
                var parallel = await Run(count, 1024, 5000, 17);
                if (TeamAdviceSearch.Compare(parallel.Plan, original.Plan) > 0)
                    throw new InvalidOperationException("Fixed-work team result regressed.");
            }
            var samples = new Dictionary<int, List<(double Milliseconds, WorkerSnapshot Activity)>>();
            foreach (int count in new[] { 1, 2, 4 }) samples[count] = [];
            for (int pass = 0; pass < 3; pass++)
                for (int index = 0; index < 3; index++)
                {
                    int count = 1 << ((pass + index) % 3);
                    var run = await Run(count, 2_000_000, 750, 17);
                    samples[count].Add((run.Milliseconds, run.Activity));
                }
            double baseline = 0;
            foreach (int count in new[] { 1, 2, 4 })
            {
                var rows = samples[count];
                double tps = rows.Select(r => r.Activity.LaneTransitions * 1000d / r.Milliseconds).Order().ElementAt(1);
                if (count == 1) baseline = tps;
                double startup = rows.Select(r => r.Activity.StartupMs).Order().ElementAt(1);
                _completedChecks.Add($"TeamLanes:n={count}:tps={tps:F0}:speedup={tps/baseline:F2}:startupMs={startup:F2}:" +
                    $"samples={string.Join('|', rows.Select(r => $"{r.Activity.LaneTransitions}/{r.Milliseconds:F1}"))}");
            }
            for (int i = 0; i < 16; i++)
                await Run(4, 512, 5000, SearchSeedSequence.Advance(17, i + 1));
            using var stop = new CancellationTokenSource();
            var profile = SolverSearchProfile.Default with { MaxExpandedNodes = 1024, SoftTimeBudgetMilliseconds = 5000 };
            try
            {
                await Task.Run(() => TeamSearchSession.RunAsync(root, check, null, profile, TeamSearchOptions.Default, null,
                    _ => stop.Cancel(), () => { }, stop.Token));
                throw new InvalidOperationException("Cancellation ignored.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (SearchWorkScheduler.ActiveLanes != 0 || TeamDecisionRoot.Capture(combat).Fingerprint != root.Fingerprint)
                throw new InvalidOperationException("Cancellation leaked a worker or the native root changed.");
            _completedChecks.Add($"TeamLanes:requests={starts}:verified={replays}:mismatches=0:valueCuts={cuts}:cancelDrained:liveUnchanged:" +
                $"turns={original.Plan.TurnsAdvanced}:loss={original.Plan.Members.Sum(m => m.HpLost)}");
        }
        finally { SolverSettings.ApplyForTesting(settings); }

        async Task<(TeamSearchResult Plan, WorkerSnapshot Activity, double Milliseconds)> Run(
            int count, int nodes, int milliseconds, int seed)
        {
            SolverSettings.ApplyForTesting(settings with { SearchThreads = count, BackgroundMode = BackgroundSearchMode.Off });
            var profile = SolverSearchProfile.Default with { MaxExpandedNodes = nodes, SoftTimeBudgetMilliseconds = milliseconds };
            var updates = new List<TeamSearchResult>();
            var (report, elapsed) = await Task.Run(async () =>
            {
                var activity = new WorkerActivity("team-benchmark");
                var clock = Stopwatch.StartNew();
                await TeamSearchSession.RunPreparedAsync(root, check, Task.FromResult<TeamWorkerRequest?>(null),
                    profile, TeamSearchOptions.Default, null, updates.Add, () => { }, default, activity, seed);
                clock.Stop();
                if (SimulationNotificationIsolation.IsActive) throw new InvalidOperationException("Leaked isolation scope.");
                return (activity.Snapshot(), clock.Elapsed.TotalMilliseconds);
            });
            if (report.LaneCount != count || report.PerLane.Take(count).Any(n => n <= 0) ||
                report.PerLane.Skip(count).Any(n => n != 0) || report.LaneTransitions > nodes || report.Requested != 0 ||
                report.Verified == 0 || SearchWorkScheduler.ActiveLanes != 0 ||
                updates.LastOrDefault() is not { Won: true, Terminal: true } chosen ||
                chosen.Transitions != report.LaneTransitions || TeamAdviceSearch.Compare(chosen, oracle) != 0 ||
                updates.Any(p => p.PreparedChoices == null || p.Exploration.ReplayMismatch != 0) ||
                updates.Zip(updates.Skip(1)).Any(p => TeamAdviceSearch.Compare(p.First, p.Second) < 0))
                throw new InvalidOperationException($"Team lane accounting/quality failed: {report}, " +
                    $"last={updates.LastOrDefault()?.Transitions}, errors={updates.LastOrDefault()?.Exploration}.");
            foreach (var candidate in updates.DistinctBy(p => p.Actions))
            {
                if (!TeamSearchSession.CheckCandidate(check, candidate, default, out _))
                    throw new InvalidOperationException("Published team lane proposal failed independent replay.");
                replays++;
            }
            starts++;
            if (count == 1 && chosen.ValueCuts != 0) throw new InvalidOperationException("Value cut entered primary lane.");
            cuts += chosen.ValueCuts;
            return (chosen, report, elapsed);
        }
    }

    internal static async Task AssertLaneQuotasAsync()
    {
        var ledger = new SearchLaneBudget(4096, 4, 2048);
        var primary = ledger[0];
        var recent = ledger[1];
        var peer = ledger[2];
        var stopped = ledger[3];
        recent.Improved();
        int next = peer.LimitFor(peer.Guaranteed);
        int extra = recent.Limit - recent.Guaranteed;
        if (primary.Guaranteed != 2048 || extra <= next - peer.Guaranteed)
            throw new InvalidOperationException("A verified improvement received no extra quota.");
        int first = recent.Limit;
        peer.LimitFor(next);
        if (recent.Limit - first >= extra) throw new InvalidOperationException("Stale credit did not decay.");
        stopped.Finish(5);
        var counts = await Task.WhenAll(Enumerable.Range(0, 3).Select(index => Task.Run(() =>
        {
            var lane = ledger[index];
            int consumed = 0;
            while (lane.LimitFor(consumed) > consumed) consumed++;
            lane.Finish(consumed);
            return consumed;
        })));
        if (counts[0] < primary.Guaranteed || counts.Sum() + 5 != ledger.Capacity)
            throw new InvalidOperationException($"Lost or double-spent a lane grant: {ledger}.");
        AssertSoloSlices();
        await AssertLateTakeoverAsync();
    }

    private static void AssertSoloSlices()
    {
        var budget = new SearchLaneBudget(2_000_000, 4, 1_000_000, solo: true);
        var productive = budget[1];
        var idle = budget[2];
        var explorer = budget[3];
        for (int n = 1; n <= 40; n++)
            if (idle.LimitFor(0, 1024 * n) == 0)
                throw new InvalidOperationException("An unsolved root retired an auxiliary lane.");
        productive.Improved();
        explorer.ObserveOpening(new(3, 5));
        idle.ObserveOpening(new(3, 5));
        productive.LimitFor(0, 1024);
        explorer.LimitFor(0, 1024);
        idle.LimitFor(idle.Guaranteed, 41 * 1024);
        if (budget[0].Guaranteed != 1_000_000 || idle.Guaranteed > 128 ||
            productive.Limit <= explorer.Limit || explorer.Limit <= idle.Limit)
            throw new InvalidOperationException($"Slice weights or opening de-duplication failed: {budget}.");
        for (int n = 42; n <= 80; n++)
            idle.LimitFor(idle.Guaranteed, n * 1024);
        if (idle.LimitFor(idle.Guaranteed, 81 * 1024) != idle.Guaranteed)
            throw new InvalidOperationException("Dominant idle helper kept consuming slices.");
        idle.Finish(idle.Guaranteed);
        // One helper left. Keep it while the primary runs, then allow fresh
        // advances to extend the tail but return unused work after a dry spell.
        explorer.Finish(0);
        for (int n = 2; n <= 100; n++)
            if (productive.LimitFor(0, n * 1024) == 0)
                throw new InvalidOperationException("The final primary/helper pair was starved.");
        budget[0].Finish(12);
        productive.Improved();
        for (int n = 101; n <= 120; n++)
            if (productive.LimitFor(0, n * 1024) == 0)
                throw new InvalidOperationException("A fresh replayed win lost its tail probe.");
        for (int n = 121; n <= 140; n++) productive.LimitFor(0, n * 1024);
        if (productive.LimitFor(0, 141 * 1024) != 0)
            throw new InvalidOperationException("Stale helper did not refund its tail.");
        productive.ReportStop("nodes", 1, 0, 0);
        productive.Finish(0);
        if (!budget.ToString().Contains("1:stop=idle_slices", StringComparison.Ordinal))
            throw new InvalidOperationException("Lost per-lane stop reason.");
    }

    private static async Task AssertLateTakeoverAsync()
    {
        var interaction = new SearchInteractionState();
        using var helpers = CancellationTokenSource.CreateLinkedTokenSource(interaction.TakeoverToken);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = helpers.Token.Register(() => done.TrySetResult());
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seed = new SolverRouteAdoptionSeed(-2, [], () => throw new InvalidOperationException("Eager materialization."));
        var update = new SolverProgress(1, 1, 0, 0, 17, 0, 100, 0, 0, 0, "正在搜索", RouteAdoptionSeed: seed)
            { Generation = interaction.TakeoverToken };
        var coordinator = Task.Run(() =>
        {
            // Deliberately block worker completion until the UI pins this late offer.
            WorkerPortfolio.WaitForLocalLanes(done.Task.WaitAsync(TimeSpan.FromSeconds(2)), helpers.Token, () =>
            {
                interaction.PublishProgress(update);
                published.TrySetResult();
            });
            return Stopwatch.GetTimestamp();
        });
        await published.Task.WaitAsync(TimeSpan.FromSeconds(2));
        long click = Stopwatch.GetTimestamp();
        if (!interaction.RequestAdoptRoute(seed) || !helpers.IsCancellationRequested || interaction.RequestApplyCurrentTurn())
            throw new InvalidOperationException("Takeover did not synchronously pin and cancel.");
        interaction.PublishProgress(update with { ExpandedNodes = 29 });
        long finished = await coordinator;
        if (Stopwatch.GetElapsedTime(click, finished).TotalMilliseconds >= 100 ||
            interaction.Progress != update || interaction.CurrentTakeoverRequest?.RouteAdoptionSeed != seed)
            throw new InvalidOperationException("Post-primary takeover was late or overwritten.");
        interaction.ResetForSearch();
        interaction.PublishProgress(update);
        if (interaction.Progress != null || interaction.TakeoverToken.IsCancellationRequested)
            throw new InvalidOperationException("A retired worker wrote to the next generation.");
    }
}
