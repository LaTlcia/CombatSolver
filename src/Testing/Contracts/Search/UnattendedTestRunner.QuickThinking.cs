using System.Text.Json;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    // SOLO-RUNTIME-DIAGNOSTICS drives the production window with an explicit monotone time.
    // Settings round-trips stay in memory and never read or write a player's profile.
    private void AssertQuickThinking()
    {
        int checks = 0;
        void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("QuickThinking: " + name);
            checks++;
        }

        var old = SolverSettings.Current;
        try
        {
            Check(new SolverSettingsData().QuickThinking, "default");
            var legacy = SolverSettings.DeserializeForTesting("""{"autoEnableFullAuto":true,"deepTimeLimitSeconds":300}""");
            Check(legacy.QuickThinking && legacy.AutoEnableFullAuto && legacy.SearchTimeLimitSeconds == 300, "legacy");
            foreach (bool quick in new[] { false, true })
            {
                var data = old with { QuickThinking = quick, AutoEnableFullAuto = !quick };
                SolverSettings.ApplyForTesting(data);
                using var json = JsonDocument.Parse(SolverSettings.CaptureSerializedSettings());
                Check(json.RootElement.GetProperty("quickThinking").GetBoolean() == quick, "JSON field");
                var roundTrip = SolverSettings.RoundTripForTesting(data);
                Check(roundTrip.QuickThinking == quick && roundTrip.AutoEnableFullAuto != quick, "independent toggles");
                Check(SolverSettings.Capture().QuickThinking == quick &&
                    SolverSettings.ResolvePerformanceValues(old) == SolverSettings.ResolvePerformanceValues(roundTrip),
                    "snapshot and fixed profile");
            }
        }
        finally { SolverSettings.ApplyForTesting(old); }

        foreach (var (budget, quick, deep) in new[]
        {
            (100, 0, 0), (40_000, 0, 0), (40_001, 6_000, 15_000), (60_000, 6_000, 15_000),
            (120_000, 12_000, 30_000), (180_000, 15_000, 45_000), (300_000, 15_000, 45_000),
            (600_000, 15_000, 45_000)
        })
        {
            Check(ThinkingWindow.PatienceMs(budget, true) == quick, $"quick {budget}");
            Check(ThinkingWindow.PatienceMs(budget, true, team: true) == 0, $"legacy team {budget}");
            Check(ThinkingWindow.PatienceMs(budget, false) == deep &&
                ThinkingWindow.PatienceMs(budget, false, team: true) == deep, $"deep {budget}");
        }

        foreach (bool team in new[] { false, true })
        {
            var window = new ThinkingWindow(300_000, false, team) { Automatic = true };
            int Left(long at) => window.AutomaticWaitMs(at, true, false);
            Check(Left(147_000) == 153_000, "no win never stalls");
            Check(Left(300_000) == 0, "no win hard deadline");
            window.Improved(7_000);
            Check(Left(99_999) == 200_001, "win before primary finished");
            window.FinishPrimary(100_000);
            Check(Left(129_000) == 16_000, "starts at primary end");
            window.Improved(140_000);
            window.FinishPrimary(164_000);
            Check(Left(170_000) == 15_000 && Left(185_000) == 0, "single window across slices");
            window.Improved(299_999);
            Check(Left(299_999) == 1 && Left(300_000) == 0, "strict improvement cannot move hard limit");

            var cache = new ThinkingWindow(300_000, false, team);
            cache.FinishPrimary(11);
            cache.Improved(11);
            Check(cache.AutomaticWaitMs(11, true, false) == 0, "preview only");
            cache.Automatic = true;
            Check(cache.AutomaticWaitMs(11_728, true, false) == 33_283, "late automatic uses elapsed wait");
            Check(cache.AutomaticWaitMs(12_000, false, false) == 0, "no work");
            Check(cache.AutomaticWaitMs(12_000, true, true) == 0, "certified bound");
            cache.Quick = true;
            Check(cache.AutomaticWaitMs(12_000, true, false) == 0, "quick bypass");
            cache.Quick = false;
            Check(cache.AutomaticWaitMs(45_010, true, false) == 1 &&
                cache.AutomaticWaitMs(45_011, true, false) == 0, "toggle does not reset clock");
            var shortRun = new ThinkingWindow(40_000, false, team) { Automatic = true };
            shortRun.FinishPrimary(0);
            shortRun.Improved(0);
            Check(shortRun.AutomaticWaitMs(39_999, true, false) == 1 &&
                shortRun.AutomaticWaitMs(40_000, true, false) == 0, "short run original budget");
        }

        var resources = new VictoryResources(0, 0, 0, true, 0, 0, 0, true, true);
        var paid = new WinCost(36, 10, 2) { Resources = resources };
        Check(WinCost.PolicyOptimal(paid), "already paid HP and bottles");
        foreach (var costly in new[] { resources with { OptionalPotions = 1 }, resources with { DeathSaves = 1 },
            resources with { RecoveredTheft = false }, resources with { GrowthAtBound = false }, resources with { HpAtBound = false } })
            Check(!WinCost.PolicyOptimal(paid with { Resources = costly }), "future cost");
        Check(!WinCost.PolicyOptimal(paid with { LostCardPenalty = 0 }) &&
            !WinCost.PolicyOptimal(paid with { Resources = null }), "unpriced loss or unknown bounds");

        TeamMemberOutcome first = new(1, 15, 0, ["P"]);
        TeamMemberOutcome second = new(2, 20, 0, []);
        TeamSearchResult win = new([new(1, "Potion", "P", null, 0)], [first, second], null, true, true, 1)
            { Terminal = true };
        TeamPotionDirective[] rules = [new(1, 0, "P", SolverPotionDirective.Force)];
        Check(TeamSearchSession.PolicyOptimal(win, rules), "verified forced use");
        Check(!TeamSearchSession.PolicyOptimal(win, []), "optional bottle");
        Check(!TeamSearchSession.PolicyOptimal(win with { Members = [first, second with { HpAfter = 0 }] }, rules),
            "casualty");
        Check(!TeamSearchSession.PolicyOptimal(win with { Members = [first, second with { HpLost = 1 }] }, rules),
            "teammate loss");
        Check(!TeamSearchSession.PolicyOptimal(win with { Members = [first with { PotionsUsed = [] },
            second with { PotionsUsed = ["P"] }] }, rules), "wrong seat");
        Check(!TeamSearchSession.PolicyOptimal(win with { HopperAllowance = 0 }, rules), "missing theft proof");
        Check(!TeamSearchSession.PolicyOptimal(win with { Terminal = false }, rules), "partial route");
        _completedChecks.Add($"QuickThinking:inMemorySettings:virtualClock:solo:team:futureCost:{checks}");
    }

    private static void AssertDeepProgress(CombatRootSnapshot root, SearchPolicySnapshot policy, SolverResult first, SolverResult better)
    {
        using var stop = new CancellationTokenSource();
        var window = new ThinkingWindow(300_000, false) { Automatic = true };
        var deep = policy with { QuickThinking = false, BudgetOverrideMilliseconds = 300_000, ForegroundWindow = window };
        var progress = new WorkerPortfolio.PortfolioProgress(root, deep, stop, default, null, window.Started);
        progress.Offer(first, 1_000);
        progress.Tick(99_999);
        progress.EndPrimary(20, first, 100_000);
        progress.Tick(129_000);
        if (stop.IsCancellationRequested || window.AutomaticWaitMs(129_000, true, false) != 16_000)
            throw new InvalidOperationException("Deep search consumed patience before primary completion.");
        progress.Offer(better, 140_000, local: true);
        progress.Offer(first, 160_000);
        progress.Offer(better, 180_000);
        progress.Tick(184_999);
        if (stop.IsCancellationRequested || !ReferenceEquals(progress.Best, better) || !progress.LocalLed)
            throw new InvalidOperationException("A late or inferior candidate displaced a verified local win.");
        progress.Tick(185_000);
        if (!stop.IsCancellationRequested || window.AutomaticWaitMs(185_000, true, false) != 0)
            throw new InvalidOperationException("An equal offer or a second wait extended the shared deadline.");
    }
}
