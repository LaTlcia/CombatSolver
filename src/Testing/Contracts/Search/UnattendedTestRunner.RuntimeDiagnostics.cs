using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    // OfflineSearchHarness SOLO-RUNTIME-DIAGNOSTICS. Force an unwind only
    // after the live primary has completed at least one simulated transition.
    private async Task AssertRuntimeDiagnosticsAsync(CombatState combat)
    {
        AssertRefinementDelays();
        AssertHealPatchDescription();
        AssertTacticalDispatch();
        await AssertWorkerProgressAsync();
        var player = combat.Players.Single();
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var bottle in player.Potions.ToArray()) bottle.Discard();
        await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), 12);
        for (int i = 0; i < 2; ++i)
            await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Hand" });
        var root = CombatRootSnapshot.Capture(combat);
        var names = SolverDisplayNames.Capture(combat);
        var damage = BattleDamageTracker.Observe(combat);
        var original = SolverSettings.Current;
        var activity = new WorkerActivity("solo-cancel");
        try
        {
            SolverSettings.ApplyForTesting(original with { SearchThreads = 2, BackgroundMode = BackgroundSearchMode.Off });
            var settings = SolverSettings.Capture();
            var policy = SolverController.CaptureSearchPolicy(settings, combat, false, null) with
            {
                Ils = CombatSearchCoordinator.AdaptiveIls, BudgetOverrideMilliseconds = 3000,
                VerifyIncrementalSearch = false, MeasurePhasePerformance = false, Interaction = null,
            };
            await Task.Run(async () =>
            {
                using var stop = new CancellationTokenSource();
                using var cpu = await SearchWorkScheduler.AcquireAsync(SearchWorkKind.ForegroundCombat, stop.Token);
                using var gc = (SearchGcScope)SearchGcPolicy.EnterSearchScope(false, settings.NoGcRegionBudgetBytes,
                    policy.MemoryPressureSignal, stop.Token);
                SolverProgress? before = null;
                try
                {
                    WorkerPortfolio.SolveAllocated(Task.FromResult<WorkerRequest?>(null), 1,
                        root, names, damage, policy, stop.Token, update =>
                        {
                            if (update.ExpandedNodes == 0 || update.TransitionCount == 0) return;
                            before = update;
                            stop.Cancel();
                            stop.Token.ThrowIfCancellationRequested();
                        }, gc, request: activity);
                    throw new InvalidOperationException("Did not cancel a nonempty primary search.");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                var report = activity.Snapshot();
                if (before == null || report.LaneCount != 2 ||
                    report.Primary is not { Stop: "cancelled", ElapsedMs: > 0 } sample ||
                    sample.Nodes != before.ExpandedNodes || sample.Transitions != before.TransitionCount ||
                    report.PerLane[0] != sample.Transitions || report.LaneTransitions != report.PerLane.Sum() ||
                    report.LaneSummary?.Contains("0:stop=cancelled", StringComparison.Ordinal) != true ||
                    activity.FinishPrimary(default, "duplicate") || activity.Snapshot().Primary != sample)
                    throw new InvalidOperationException($"Incorrect cancelled work: {report}");
            });
        }
        finally { SolverSettings.ApplyForTesting(original); }
        if (SearchWorkScheduler.ActiveLanes != 0 || ContinuationStamp.CaptureLive(combat) != root.ContinuationStamp)
            throw new InvalidOperationException("Cancelled search retained a lease or changed the root.");
        _completedChecks.Add($"RuntimeDiagnostics:CancelledPrimary={activity.Snapshot().PerLane[0]}:Once:WorkerPartialFinal:Backoff:HealOwner:TacticalPrefix");
    }

    private static void AssertTacticalDispatch()
    {
        if (!WorkerPortfolio.HasWorkerWindow(1_500, 100, false, true, false, false, true, true, true)
            || WorkerPortfolio.HasWorkerWindow(1_500, 100, false, true, false, false, false, true, true)
            || WorkerPortfolio.HasWorkerWindow(1_500, 100, false, false, true, false, true, true, true))
            throw new InvalidOperationException("Incorrect cold/warm tactical admission.");
        if (!WorkerPortfolio.AwaitDeeperSeed(5_000, 4_200, 200, false, false, 2)
            || WorkerPortfolio.AwaitDeeperSeed(5_000, 3_600, 800, false, false, 2)
            || WorkerPortfolio.AwaitDeeperSeed(5_000, 3_600, 1_000, true, false, 2)
            || WorkerPortfolio.AwaitDeeperSeed(2_000, 1_800, 100, true, false, 2)
            || WorkerPortfolio.AwaitDeeperSeed(5_000, 4_200, 200, true, false, 3)
            || WorkerPortfolio.AwaitDeeperSeed(5_000, 4_200, 200, true, true, 2))
            throw new InvalidOperationException("Staggered tactical dispatch missed its bounded window.");

        PlanCardToken token = new("X", 1, "immutable", 1, 2, "card");
        PlanCardChoice choice = new(PlanChoiceEffect.Discard, PileType.Hand, [token]);
        var prefix = new IlsOpeningPool.Seed(OpeningFamily.Cycle, IlsOpeningPool.Freeze([
            new(PlanActionKind.PlayCard, 1, "Y", CardStateKey: "receipt", Choice: choice, NestedChoices: [choice]),
            new(PlanActionKind.EndTurn, 1, TurnStartChoices: [choice with { Timing = PlanChoiceTiming.PlayerTurnStart }]),
            new(PlanActionKind.EndTurn, 2)]),
            new(ulong.MaxValue, 7), new("boundary"), 4, 0, 0);
        var pool = new IlsOpeningPool(0);
        pool.Publish(3, [prefix], 1, 1, 1, 0, 1);
        var request = new WorkerRequest(Guid.NewGuid(), 1, new([], 0, 0, [], [], "", "", 0), [], "X",
            "root", [], false, [], new(0, 0, 0, []), null, 42, 100, 1500, Guid.Empty, Guid.Empty)
            { Tactic = WorkerTactic.EngineCycle, TacticalSeed = pool.Peek(OpeningFamily.Cycle) };
        var copy = JsonSerializer.Deserialize<WorkerRequest>(JsonSerializer.SerializeToUtf8Bytes(request))!;
        var cycle = copy.ResolveIls();
        var tempo = (copy with { Tactic = WorkerTactic.TempoRescue, Seed = 43 }).ResolveIls();
        if (cycle is not { Role: IlsRole.Conserve, TacticalPreference: OpeningFamily.Cycle, Seed: 42 }
            || tempo is not { Role: IlsRole.Rescue, TacticalPreference: OpeningFamily.Tempo, Seed: 43 }
            || tempo.Enabled(IlsFeatures.Widen) || cycle.TacticalSeed is not { } decoded ||
            decoded.Stamp != prefix.Stamp || decoded.State != prefix.State || copy.PrefixTurn != 3 ||
            decoded.Actions[0].CardStateKey != "receipt" || decoded.Actions[0].NestedChoices?[0].Cards[0] != token ||
            decoded.Actions[1].TurnStartChoices?[0].Timing != PlanChoiceTiming.PlayerTurnStart ||
            pool.Take(OpeningFamily.Cycle, 0) != prefix)
            throw new InvalidOperationException("Worker role, receipt or local ownership lost during transport.");

        var trace = new WorkerTrace();
        trace.Assign(request);
        trace.Advance(WorkerStage.Admitted);
        trace.ProcessStarted(123);
        trace.Advance(WorkerStage.RootRestored);
        trace.Advance(WorkerStage.SearchStarted);
        var wire = new WorkerProcess.ProcessWork(request, request.RequestId, request.Nodes, request.TimeMs, trace);
        Reject(wire.RequirePrefixReceipt);
        Reject(() => wire.ReadCounts($"DONE {request.RequestId} 10 200 1000", "DONE"));
        Reject(() => wire.AcknowledgePrefix((copy with { RequestId = Guid.NewGuid() }).PrefixReceipt));
        Reject(() => (copy with { TacticalSeed = prefix with { Actions = [new(PlanActionKind.PlayCard, 1)] } }).ResolveIls());
        wire.AcknowledgePrefix(copy.PrefixReceipt);
        Reject(() => wire.AcknowledgePrefix(copy.PrefixReceipt));
        var done = wire.ReadCounts($"DONE {request.RequestId} 10 200 10000000000", "DONE");
        trace.Report(done.Nodes, done.Transitions, true, done.AllocatedBytes);
        if (trace.Read() is not { PrefixAccepted: true, PrefixTurn: 3, AllocatedBytes: 10_000_000_000 })
            throw new InvalidOperationException("Lost worker prefix or allocation receipt.");

        static void Reject(Action call)
        {
            try { call(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Invalid tactical receipt accepted.");
        }
    }

    private static async Task AssertWorkerProgressAsync()
    {
        var id = Guid.NewGuid();
        var activity = new WorkerActivity("solo-protocol");
        var trace = activity.Request();
        trace.Advance(WorkerStage.Admitted);
        trace.ProcessStarted(1);
        trace.Advance(WorkerStage.RootRestored);
        trace.Advance(WorkerStage.SearchStarted);
        var work = new WorkerProcess.ProcessWork(new object(), id, 64, 1000, trace);
        using var stream = new MemoryStream();
        await WorkerFrame.WriteAsync(stream, $"PROGRESS {id} 4 17");
        await WorkerFrame.WriteAsync(stream, $"PROGRESS {id} 6 21");
        await WorkerFrame.WriteAsync(stream, $"DONE {id} 8 25");
        stream.Position = 0;
        for (int i = 0; i < 2; ++i) work.Progress((await WorkerFrame.ReadAsync(stream, false)).Control);
        var partial = activity.Snapshot();
        if (partial.Completed != 0 || partial.Transitions != 21 ||
            partial.Children.Single() is not { Final: false, Nodes: 6, ProgressReports: 2 })
            throw new InvalidOperationException($"Incorrect cumulative progress: {partial}");
        Reject($"PROGRESS {Guid.NewGuid()} 8 25");
        Reject($"PROGRESS {id} 65 27");
        Reject($"PROGRESS {id} 7 20");
        var done = work.ReadCounts((await WorkerFrame.ReadAsync(stream, false)).Control, "DONE");
        trace.Report(done.Nodes, done.Transitions, final: true);
        trace.Advance(WorkerStage.Completed);
        Reject($"PROGRESS {id} 9 26");
        var complete = activity.Snapshot();
        if (complete.Completed != 1 || complete.Transitions != 25 ||
            complete.Children.Single() is not { Final: true, Nodes: 8, ProgressReports: 2 })
            throw new InvalidOperationException($"Incorrect final work: {complete}");

        void Reject(string packet)
        {
            try { work.Progress(packet); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException($"Invalid worker packet accepted: {packet}");
        }
    }

    private static void AssertRefinementDelays()
    {
        var backoff = new CurrentCombatRefinement.Backoff(8, 17, 1);
        var immediate = new WinCost(17, 8, 1);
        var later = immediate with { KillTurn = 9 };
        if (backoff.DelayMs(immediate, true) < 5000 || WinCost.PolicyOptimal(immediate) ||
            backoff.DelayMs(later, true) != 0 || backoff.DelayMs(immediate with { Loss = 18 }, true) != 0 ||
            backoff.DelayMs(immediate with { Potions = 2 }, true) != 0)
            throw new InvalidOperationException("Clean same-turn backoff changed victory policy or used lifetime losses.");
        foreach (int expected in new[] { 100, 100, 500, 1000, 2000, 4000, 8000, 16000, 16000 })
        {
            backoff.Observe(later, later, false);
            if (backoff.DelayMs(later, false) != expected)
                throw new InvalidOperationException($"Incorrect equal-cost backoff at {expected}ms.");
        }
        backoff.Observe(later, later, true);
        if (backoff.DelayMs(later, false) != 100) throw new InvalidOperationException("Improvement did not reset backoff.");
    }

    private static void AssertHealPatchDescription()
    {
        var target = AccessTools.Method(typeof(CreatureCmd), nameof(CreatureCmd.Heal),
            [typeof(Creature), typeof(decimal), typeof(bool)])!;
        var harmony = new Harmony("combatsolver.testing.heal-owner");
        var before = PredictionRitsuHealingAudit.CaptureHealingRejection();
        try
        {
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(UnattendedTestRunner), nameof(HealingDiagnosticPostfix)));
            string? reason = PredictionRitsuHealingAudit.CaptureHealingRejection();
            string detail = PredictionRitsuHealingAudit.DescribeHealingPatches(reason);
            if (reason != "ritsu-heal-patch" || !detail.Contains($"target={typeof(CreatureCmd).FullName}.Heal kind=Postfix") ||
                !detail.Contains($"owner={harmony.Id} assembly={typeof(UnattendedTestRunner).Assembly.GetName().Name} ") ||
                !detail.Contains(nameof(HealingDiagnosticPostfix)))
                throw new InvalidOperationException($"Missing healing rejection attribution: {reason} {detail}");
        }
        finally { harmony.Unpatch(target, HarmonyPatchType.Postfix, harmony.Id); }
        if (PredictionRitsuHealingAudit.CaptureHealingRejection() != before)
            throw new InvalidOperationException("Removing diagnostic patch did not restore the original healing gate.");
    }

    private static void HealingDiagnosticPostfix() { }
}
