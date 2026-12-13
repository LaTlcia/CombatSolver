using System.Diagnostics;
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
        AssertQuickThinking();
        AssertRefinementDelays();
        AssertHealPatchDescription();
        AssertTacticalDispatch();
        await AssertWorkerProgressAsync();
        var player = combat.Players.Single();
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var bottle in player.Potions.ToArray()) bottle.Discard();
        await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), 12);
        for (int i = 0; i < 2; ++i)
        {
            await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Hand" });
            await InjectCardAsync(combat, player, new() { CardId = "BLOODLETTING", Pile = "Hand" });
        }
        var pay = new PlanAction(PlanActionKind.PlayCard, player.PlayerCombatState!.TurnNumber, CardId: "BLOODLETTING");
        var strike = new PlanAction(PlanActionKind.PlayCard, pay.Turn, CardId: "STRIKE_IRONCLAD",
            TargetCombatId: combat.Enemies.Single().CombatId);
        var root = CombatRootSnapshot.Capture(combat);
        var names = SolverDisplayNames.Capture(combat);
        var damage = BattleDamageTracker.Observe(combat);
        var original = SolverSettings.Current;
        var activity = new WorkerActivity("solo-cancel");
        try
        {
            SolverSettings.ApplyForTesting(original with { SearchThreads = 2, BackgroundMode = BackgroundSearchMode.Off });
            var settings = SolverSettings.Capture();
            string? cancelled = null;
            var policy = SolverController.CaptureSearchPolicy(settings, combat, false, null) with
            {
                Ils = CombatSearchCoordinator.AdaptiveIls, BudgetOverrideMilliseconds = 3000,
                VerifyIncrementalSearch = false, MeasurePhasePerformance = false, Interaction = null,
                Diagnostics = new(message =>
                {
                    if (message.Contains(" ILS_RUN ", StringComparison.Ordinal)) cancelled = message;
                }, static _ => { })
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
                if (cancelled == null || !cancelled.Contains("stop=cancelled", StringComparison.Ordinal)
                    || !cancelled.Contains("survival_restarts=", StringComparison.Ordinal))
                    throw new InvalidOperationException("Cancelled search lost its ILS counters.");
                if (before == null || report.LaneCount != 2 ||
                    report.Primary is not { Stop: "cancelled", ElapsedMs: > 0 } sample ||
                    sample.Nodes is <= 0 || sample.Nodes > before.ExpandedNodes || sample.Transitions != before.TransitionCount ||
                    before.ReviewedWorldlines != before.ExpandedNodes ||
                    report.PerLane[0] != sample.Transitions || report.LaneTransitions != report.PerLane.Sum() ||
                    report.LaneSummary?.Contains("0:stop=cancelled", StringComparison.Ordinal) != true ||
                    activity.FinishPrimary(default, "duplicate") || activity.Snapshot().Primary != sample)
                    throw new InvalidOperationException($"Incorrect cancelled work: {report}");

                // Two real, non-optimal wins from the same root. Advance only
                // the coordinator clock, never sleep or run a 600 s search.
                var options = policy with { HopperRecoveryHpAllowance = 3, QuickThinking = true,
                    Profile = policy.Profile with { MaxExpandedNodes = 1000 }, BudgetOverrideMilliseconds = 600_000 };
                SolverResult Win(PlanAction[] actions) => new CombatBeamSolver(root, names, damage, options,
                    searchProfile: options.Profile, fixedPrefixActions: actions).Solve();
                AssertPortfolioProgress(root, options, Win([pay, pay, strike, strike]), Win([pay, strike, strike]));
            });
        }
        finally { SolverSettings.ApplyForTesting(original); }
        if (SearchWorkScheduler.ActiveLanes != 0 || ContinuationStamp.CaptureLive(combat) != root.ContinuationStamp)
            throw new InvalidOperationException("Cancelled search retained a lease or changed the root.");
        _completedChecks.Add($"RuntimeDiagnostics:CancelledPrimary={activity.Snapshot().PerLane[0]}:Once:WorkerPartialFinal:Backoff:HealOwner:TacticalPrefix");
        _completedChecks.Add("PortfolioProgress:Active:Waiting:100ms:Monotone:Adoption:NoWin:Patience:WinCost:Hopper");
    }

    private static void AssertPortfolioProgress(CombatRootSnapshot root, SearchPolicySnapshot policy,
        SolverResult first, SolverResult better)
    {
        if (first.CompleteVictoryCost is not { } a || better.CompleteVictoryCost is not { } b ||
            b.CompareTo(a) >= 0 || WinCost.PolicyOptimal(b))
            throw new InvalidOperationException($"Expected two improvable victories: {first.CompleteVictoryCost}, {better.CompleteVictoryCost}");
        foreach (var (budget, patience) in new[] { (2000, 0), (15000, 0), (40000, 0), (60000, 6000), (120000, 12000), (600000, 15000) })
            if (WorkerPortfolio.PortfolioProgress.PatienceMs(budget) != patience)
                throw new InvalidOperationException($"Incorrect improvement window for {budget}ms.");

        using var stop = new CancellationTokenSource();
        var interaction = new SearchInteractionState();
        List<SolverProgress> updates = [];
        var progress = new WorkerPortfolio.PortfolioProgress(root, policy, stop, interaction.TakeoverToken,
            updates.Add, Stopwatch.GetTimestamp());
        var lane = new WorkerPortfolio.LocalLane(new SearchLaneBudget(1000, 2, 500, solo: true)[1]) { Expanded = 5 };
        var closeRace = new WorkerActivity("receipt-close");
        var trace = closeRace.Request();
        progress.Local.Add(lane);
        progress.Children.Add(trace);
        trace.Report(7, 23, false);
        var raw = new SolverProgress(1, 1, 0, 0, 20, 20, 500, 0, 0, 0, "正在搜索");
        progress.Primary(raw);
        if (updates.Single() is not { ExpandedNodes: 32, ReviewedWorldlines: 32, MaxNodes: 1000 })
            throw new InvalidOperationException("Primary progress omitted concurrent work.");
        progress.EndPrimary(20, null, 39_500);
        progress.Tick(100_000);
        if (stop.IsCancellationRequested) throw new InvalidOperationException("Stopped a rescue without a win.");
        lane.Expanded = 10;
        trace.Report(11, 38, false);
        progress.Tick(100_099);
        if (updates.Count != 2) throw new InvalidOperationException("Heartbeat flooded UI.");
        progress.Tick(100_100);
        if (updates.Count != 3 || updates[^1].ExpandedNodes != 41)
            throw new InvalidOperationException("Idle primary failed to publish fresh cumulative receipts.");
        lane.Offer(first);
        progress.Tick(101_000);
        var won = updates[^1];
        progress.SealChildren(11);
        var receipt = trace.CloseAccounting();
        trace.Report(21, 56, true); // after the process receipt was closed
        if (receipt != trace.CloseAccounting() || closeRace.Snapshot().Children.Single() is not
                { Nodes: 11, Transitions: 38, Final: false } || !trace.Read().Final)
            throw new InvalidOperationException("A draining child rewrote the portfolio totals.");
        lane.Expanded = 15;
        progress.Tick(101_100);
        var beat = updates[^1];
        if (beat.ExpandedNodes != 46 || beat.ElapsedMilliseconds != 101_100 ||
            beat.CompleteVictoryCost != a || beat.Generation != interaction.TakeoverToken ||
            !ReferenceEquals(beat.CurrentBestResult, won.CurrentBestResult) ||
            !ReferenceEquals(beat.RouteAdoptionSeed, won.RouteAdoptionSeed) ||
            !ReferenceEquals(beat.SpeculativeRoutePreview, won.SpeculativeRoutePreview))
            throw new InvalidOperationException("Tail heartbeat replaced the pinned candidate or counted a late receipt.");
        progress.Offer(better, 115_900);
        progress.Tick(116_000);
        var evidence = first.ForNewRequest(SolverResultScope.SearchCompletion);
        evidence.HopperEscapeLoss = 4;
        lane.Offer(evidence);
        progress.Tick(130_800);
        lane.Expanded = 1100;
        progress.Offer(evidence, 140_000); // repeated evidence must not extend the window
        progress.Tick(145_799);
        if (stop.IsCancellationRequested || updates[^1] is not { ExpandedNodes: 1000, ReviewedWorldlines: 1000 } final ||
            final.CompleteVictoryCost != b || final.RouteAdoptionSeed?.Materialize().HopperEscapeLoss != 4)
            throw new InvalidOperationException("Global improvement, evidence or node cap lost during tail.");
        progress.Tick(145_800);
        if (!stop.IsCancellationRequested) throw new InvalidOperationException("Stale offers prolonged the tail.");

        using var done = new CancellationTokenSource();
        var early = new WorkerPortfolio.PortfolioProgress(root, policy, done, default, updates.Add, Stopwatch.GetTimestamp());
        early.Offer(first, 780);
        early.Primary(raw);
        early.Tick(35_000);
        early.EndPrimary(20, first, 39_500);
        early.Tick(54_499);
        if (done.IsCancellationRequested || updates[^1].CompleteVictoryCost != a)
            throw new InvalidOperationException("A win before primary completion consumed the improvement window.");
        early.Tick(54_500);
        if (!done.IsCancellationRequested) throw new InvalidOperationException("Primary completion did not start patience.");
        AssertDeepProgress(root, policy, first, better);
    }

    private static void AssertTacticalDispatch()
    {
        if (WorkerPortfolio.TacticSlice(10_000, true, 0) != 10_000 ||
            WorkerPortfolio.TacticSlice(32_000, false, 0) != 32_000 ||
            WorkerPortfolio.TacticSlice(600_000, true, 0) != 18_000 ||
            WorkerPortfolio.TacticSlice(600_000, true, 6) != 600_000)
            throw new InvalidOperationException("Worker rotation violated the request window.");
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
