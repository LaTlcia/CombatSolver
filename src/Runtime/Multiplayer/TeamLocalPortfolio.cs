using System.Diagnostics;

namespace CombatSolver;

// The session owns lane zero's CPU lease and the independent replay root.
// Each helper posts cumulative improvements to one slot. Only the coordinator
// drains these slots, replays proposals, and updates the published frontier.
internal static class TeamLocalPortfolio
{
    private sealed class Helper(SearchLaneBudget.Lane quota, WorkerActivity activity)
    {
        private TeamSearchResult? _latest;
        internal Task<TeamSearchResult> Completion = null!;
        internal void Offer(TeamSearchResult candidate) => Interlocked.Exchange(ref _latest, candidate);
        internal TeamSearchResult? Take() => Interlocked.Exchange(ref _latest, null);
        internal void Improved() { quota.Improved(); activity.Improved(); }
    }

    internal static int Capacity(TeamDecisionRoot root, int nodes, int threads)
    {
        if (threads <= 1 || nodes < 128 || root.Boundary != null || root.NativeRoot == null) return 1;
        var combat = (SimulatedCombatState)root.NativeRoot.Simulator.State.CombatState;
        if (combat.RootRunModSubscriberCount != 0 || combat.RootCombatModSubscriberCount != 0 ||
            combat.RootHasBaseLibCardModifiers || combat.AdaptedOnPlay != null) return 1;
        return 1 + Math.Min(3, Math.Min(threads - 1, nodes / 128));
    }

    internal static TeamSearchResult Solve(TeamDecisionRoot root, int nodes, TimeSpan time, int[] seeds,
        int share, TeamSearchOptions options, TeamAction[]? incumbent, WorkerActivity activity,
        Action<int> started, Action<TeamSearchResult> offer, CancellationToken token, Action<string>? log = null,
        Action<TeamSearchResult>? primaryFinished = null, Func<bool>? stopHelpers = null)
    {
        var clock = Stopwatch.StartNew();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var permits = new Queue<SearchWorkLease>();
        var helpers = new List<Helper>(seeds.Length - 1);
        SearchLaneBudget? budget = null;
        try
        {
            for (int i = 1; i < seeds.Length; ++i)
            {
                var cpu = SearchWorkScheduler.TryAcquire(SearchWorkKind.RefineCurrentCombat, stop.Token);
                if (cpu == null) break;
                permits.Enqueue(cpu);
            }
            budget = new(nodes, permits.Count + 1, nodes - permits.Count * share);
            if (permits.Count == 0)
            {
                started(0);
                var single = TeamAdviceSearch.SearchConfigured(root, nodes, time - clock.Elapsed,
                    token, offer, seeds[0], options, incumbent, SearchSeedSequence.BlockSize, budget[0]);
                budget[0].Finish(single.Transitions);
                activity.AddTransitions(single.Transitions);
                if (!token.IsCancellationRequested) primaryFinished?.Invoke(single);
                return single;
            }

            using var isolation = SimulationNotificationIsolation.Enter(frozenLane: true);
            while (permits.TryPeek(out var next))
            {
                int index = helpers.Count + 1;
                var quota = budget[index];
                var helper = new Helper(quota, activity);
                // Fork on the owner thread before releasing a root to another thread.
                var frozen = root.ForkForVerification();
                var cpu = next;
                helper.Completion = Task.Factory.StartNew(() =>
                {
                    using (cpu)
                    using (SimulationNotificationIsolation.Enter(frozenLane: true))
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                        started(index);
                        var remaining = time - clock.Elapsed;
                        // Only the primary runs the deterministic endgame proof and
                        // alternative-belt audit. Helpers own their rollout cache and RNG.
                        var result = remaining <= TimeSpan.Zero || cpu.Token.IsCancellationRequested
                            ? new TeamSearchResult([], [], null, false, false, 0)
                            : TeamPotionSearch.Search(frozen, nodes, remaining, cpu.Token, helper.Offer,
                                seeds[index], options, incumbent, SearchSeedSequence.BlockSize, quota);
                        quota.Finish(result.Transitions);
                        activity.AddTransitions(result.Transitions, index);
                        helper.Offer(result);
                        return result;
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                permits.Dequeue();
                helpers.Add(helper);
            }
            var primary = budget[0];
            started(0);
            var main = TeamAdviceSearch.SearchConfigured(root, nodes, time - clock.Elapsed, token,
                candidate => offer(candidate with { MarkImproved = primary.Improved }),
                seeds[0], options, incumbent, SearchSeedSequence.BlockSize, primary, Drain);
            primary.Finish(main.Transitions);
            activity.AddTransitions(main.Transitions);
            if (!token.IsCancellationRequested) primaryFinished?.Invoke(main);
            if (main.Complete) stop.Cancel();
            var joined = Task.WhenAll(helpers.Select(lane => lane.Completion));
            while (!joined.IsCompleted)
            {
                Drain();
                if (stopHelpers?.Invoke() == true) stop.Cancel();
                Task.WaitAny([joined], 8);
            }
            var results = joined.GetAwaiter().GetResult();
            Drain();
            int transitions = checked(main.Transitions + results.Sum(r => r.Transitions));
            if (transitions > nodes) throw new InvalidOperationException("Team lanes exceeded the slice budget.");
            return main with
            {
                Transitions = transitions,
                Restarts = main.Restarts + results.Sum(r => r.Restarts),
                Rollouts = main.Rollouts + results.Sum(r => r.Rollouts),
                ValueCuts = results.Sum(r => r.ValueCuts),
                Exploration = results.Aggregate(main.Exploration, (total, result) => total + result.Exploration)
            };
        }
        finally
        {
            stop.Cancel();
            while (permits.TryDequeue(out var unused)) unused.Dispose();
            if (helpers.Any(l => !l.Completion.IsCompletedSuccessfully))
                Task.WhenAll(helpers.Select(l => l.Completion)).GetAwaiter().GetResult();
            if (budget != null) log?.Invoke($"[CombatSolver/TeamSearch] {budget}");
        }

        void Drain()
        {
            foreach (var lane in helpers)
            {
                if (lane.Completion.IsFaulted) lane.Completion.GetAwaiter().GetResult();
                if (lane.Take() is { } candidate)
                    offer(candidate with { MarkImproved = lane.Improved });
            }
        }
    }
}
