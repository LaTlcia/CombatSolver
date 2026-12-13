using System.Diagnostics;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal static partial class TeamPotionSearch
{
    // The paused command is an input, not a free action to replay after the prompt.
    // Each settled answer starts a normal independent team search. The public route
    // retains its receipt so that local and worker verification start at the same cursor.
    private static TeamSearchResult SearchPending(TeamDecisionRoot root, int capacity, TimeSpan time,
        CancellationToken token, Action<TeamSearchResult>? publish, int seed, TeamSearchOptions options,
        TeamAction[]? winning, int seedCount, SearchLaneBudget.Lane? lane, int prior, Action? poll, Action<int>? report)
    {
        using var isolation = SimulationNotificationIsolation.Enter();
        var clock = Stopwatch.StartNew();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(time > TimeSpan.Zero ? time : TimeSpan.Zero);
        var role = lane == null ? options.OpeningRole : (IlsRole)lane.Index;
        var preference = new IlsOptions(seed) { Role = role };
        var prompt = root.Pending!;
        var start = root.NativeRoot!.ForSearch(options, null);
        int spent = 0, covered = 0;
        TeamSearchResult? best = null;
        var exits = new TeamExitCandidates();
        TeamExplorationStats stats = default;
        var openings = new List<(TeamAction Head, TeamNativePotionBranch Position, double Rank)>();
        bool limited = false;
        try
        {
            int limit = Math.Min(TeamSearchOptions.ChoiceWidthLimit, Math.Min(capacity, (lane?.Limit ?? int.MaxValue) - prior));
            if (limit <= 0)
                return new([], [], "搜索预算已用完，保留已评估路线", false, false, 0)
                    { BoundaryKind = TeamBoundaryKind.BudgetExhausted, Exploration = stats.Add(TeamBoundaryKind.BudgetExhausted) };
            var priors = role == IlsRole.Primary || prompt.Trigger != null ? null : new CombatBeamSolver.OpeningPriors();
            foreach (var (head, position) in start.PendingSuccessors(prompt, stop.Token,
                observe: priors == null ? null : priors.Observe))
            {
                spent++;
                var state = position.Simulator.State;
                var player = state.Players.Single(p => p.NetId == prompt.Actor);
                var pc = state.GetPlayerCombatState(player);
                double score = CombatBeamSolver.OpeningHandUtility(pc, preference, int.MaxValue);
                if (priors != null) score += priors.Bonus(position.LastRoundChoices, preference);
                if (position.Won) score = double.PositiveInfinity;
                openings.Add((head, position, score));
                if (spent >= limit) { limited = true; break; }
            }
            if (role != IlsRole.Primary && openings.Count > 1)
            {
                // Stable ties distribute even value-equivalent opening families.
                int offset = ((int)role - 1) % openings.Count;
                var focus = openings.Skip(offset).Concat(openings.Take(offset)).MaxBy(o => o.Rank);
                openings.Clear();
                openings.Add(focus);
            }
            for (int i = 0; i < openings.Count && spent < capacity; ++i)
            {
                stop.Token.ThrowIfCancellationRequested();
                poll?.Invoke();
                var (head, position, _) = openings[i];
                int left = openings.Count - i;
                var slice = (time - clock.Elapsed) / left;
                int quota = Math.Min(capacity - spent, (lane?.LimitFor(prior + spent) ?? int.MaxValue) - prior - spent);
                if (quota <= 0 || slice <= TimeSpan.Zero) break;
                int share = left == 1 ? capacity - spent : Math.Max(1, quota / left);
                var active = winning is { Length: > 1 } && Same(winning[0], head) ? winning[1..] : null;
                void Offer(TeamSearchResult suffix)
                {
                    if (suffix.Members.Length == 0) return;
                    var route = Prepend(head, suffix);
                    foreach (var exit in route.ExitCandidates) exits.Offer(exit);
                    if (best != null && TeamAdviceSearch.Compare(route, best) >= 0) return;
                    best = route with { Transitions = spent + suffix.Transitions };
                    publish?.Invoke(best);
                }
                var result = Search(root.AfterPrompt(position), share, slice, stop.Token, Offer, seed,
                    options, active, seedCount, lane, prior + spent, poll, report);
                Offer(result);
                spent += result.Transitions;
                covered++;
                stats += result.Exploration;
                report?.Invoke(prior + spent);
                if (best?.Complete == true) break;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && (lane != null || !token.IsCancellationRequested)) { }
        if (limited || start.HasUnresolvedSuccessors) stats = stats.Add(TeamBoundaryKind.ChoiceSamplingLimited);
        if (best != null) return best with { Transitions = spent, ExitCandidates = exits.All, Exploration = stats };
        bool budget = stop.IsCancellationRequested || covered < openings.Count || spent >= capacity;
        var kind = budget ? TeamBoundaryKind.BudgetExhausted : TeamBoundaryKind.ReplayMismatch;
        return new([], [], budget ? "搜索预算已用完，保留已评估路线" : "选牌路线未能核验", false, false, spent)
            { BoundaryKind = kind, Exploration = stats.Add(kind) };
    }

    private static TeamSearchResult Prepend(TeamAction head, TeamSearchResult result)
    {
        TeamHopperWitness? Bind(TeamHopperWitness? w) => w == null ? null : w with { Actions = [head, ..w.Actions] };
        return result with
        {
            Actions = [head, ..result.Actions],
            ExitCandidates = result.ExitCandidates.Select(e => e with { Actions = [head, ..e.Actions] }).ToArray(),
            HopperRoutes = result.HopperRoutes is not { } h ? null : h with { Recovery = Bind(h.Recovery), Escape = Bind(h.Escape) },
            PreparedChoices = null
        };
    }
}
