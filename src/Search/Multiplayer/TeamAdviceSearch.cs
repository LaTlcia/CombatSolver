namespace CombatSolver;

internal sealed record TeamAction(ulong ActorId, string Kind, string ItemId, uint? TargetId, int? Slot = null, string[]? Choices = null);
internal sealed record TeamObservedAction(TeamAction Action, uint? PhysicalCardId, int Round, string? GeneratedCardKey = null);
internal sealed record TeamMemberOutcome(ulong PlayerId, int HpAfter, int HpLost, string[] PotionsUsed, int DirectKillHpLost = 0, int HpRecovered = 0);
// Count affected expansions, not theoretical combinations or unchosen route failures.
internal readonly record struct TeamExplorationStats(int UnsupportedSemantic, int ChoiceSamplingLimited,
    int InterleavingConflict, int BudgetExhausted, int ReplayMismatch)
{
    internal TeamExplorationStats Add(TeamBoundaryKind limits)
    {
        int Hit(TeamBoundaryKind flag) => (limits & flag) == 0 ? 0 : 1;
        return new(UnsupportedSemantic + Hit(TeamBoundaryKind.UnsupportedSemantic),
            ChoiceSamplingLimited + Hit(TeamBoundaryKind.ChoiceSamplingLimited),
            InterleavingConflict + Hit(TeamBoundaryKind.InterleavingConflict),
            BudgetExhausted + Hit(TeamBoundaryKind.BudgetExhausted), ReplayMismatch + Hit(TeamBoundaryKind.ReplayMismatch));
    }

    public static TeamExplorationStats operator +(TeamExplorationStats a, TeamExplorationStats b) =>
        new(a.UnsupportedSemantic + b.UnsupportedSemantic, a.ChoiceSamplingLimited + b.ChoiceSamplingLimited,
            a.InterleavingConflict + b.InterleavingConflict, a.BudgetExhausted + b.BudgetExhausted,
            a.ReplayMismatch + b.ReplayMismatch);
}

internal sealed record TeamSearchResult(TeamAction[] Actions, TeamMemberOutcome[] Members, string? Boundary,
    bool Complete, bool Won, int Transitions)
{
    public TeamBoundaryKind BoundaryKind { get; init; }
    public TeamExplorationStats Exploration { get; init; }
    public int RefinementRestarts { get; init; }
    internal int SeedsConsumed { get; init; }
    internal int ValueCuts { get; init; }
    internal int PolicyRows { get; init; }
    internal int ActionsDeferred { get; init; }
    internal int ChoiceRows { get; init; }
    internal int ChoicesDeferred { get; init; }
    internal int JointMutations { get; init; }
    internal int BoundaryRestarts { get; init; }
    internal int BoundaryTransitions { get; init; }
    public int LastSeed { get; init; }
    internal Action? MarkImproved { get; init; }
    internal TeamChoiceTokens? PreparedChoices { get; init; }
    public HopperTheftForecast? HopperForecast { get; init; }
    public int? HopperAllowance { get; init; }
    public string? HopperRoot { get; init; }
    public TeamHopperRoutes? HopperRoutes { get; init; }
    public Api.CombatVerdict Verdict { get; init; }
    public string? Proof { get; init; }
    public TeamVictoryCandidate[] ExitCandidates { get; init; } = [];
    public TeamCombatExit[] NativeExits { get; init; } = [];
    public string? NativeVerificationBoundary { get; init; }
    public int NativeCandidatesSubmitted { get; init; }
    public bool Terminal { get; init; }
    public int RemainingEnemyHp { get; init; } = int.MaxValue;
    public int? EffectiveEnemyHp { get; init; }
    public int TurnsAdvanced { get; init; }
    public int Restarts { get; init; }
    public int Rollouts { get; init; }
    public int FailureBacktracks { get; init; }
    public int WinningRouteRepairs { get; init; }
    public int RestoredSteps { get; init; }
    public int PhaseLimitHits { get; init; }
    public int ActionLimitHits { get; init; }
    public long CacheHits { get; init; }
    public int CachePeakEntries { get; init; }
    public long BranchForks { get; init; }
}

internal static class TeamAdviceSearch
{
    internal static int Compare(TeamSearchResult left, TeamSearchResult right)
    {
        if (left.Members.Length == 0 || right.Members.Length == 0)
            return (left.Members.Length == 0).CompareTo(right.Members.Length == 0);
        return Rank(left).CompareTo(Rank(right));

        static (int, int, long, int, int, int) Rank(TeamSearchResult result) =>
            RankOutcome(result.Won, result.Terminal, result.Members.Count(m => m.HpAfter <= 0),
                result.Members.Sum(m => m.HpLost), result.Members.Sum(m => m.PotionsUsed.Length),
                result.EffectiveEnemyHp ?? result.RemainingEnemyHp, result.TurnsAdvanced, result.HopperAllowance, TeamHopperRoutes.Lost(result.HopperForecast));
    }

    internal static (int, int, long, int, int, int) RankOutcome(bool won, bool terminal,
        int deaths, int loss, int potions, int enemyHp, int phases, int? allowance = null, bool lost = false)
        // Double the HP cost to leave one tie-breaking bit for a card lost at exact allowance.
        => won ? (0, deaths, 2L * (loss + (lost ? (long)allowance.GetValueOrDefault() : 0L))
            + (allowance.HasValue && lost ? 1 : 0), potions, 0, phases)
            : terminal ? (2, deaths, loss, potions, enemyHp, phases)
            : (1, deaths, enemyHp, loss, potions, phases);

    internal static TeamSearchResult Search(TeamDecisionRoot root, int transitionBudget, TimeSpan timeBudget,
        CancellationToken cancellation) => SearchAdaptive(root, transitionBudget, timeBudget, cancellation, null);

    internal static TeamSearchResult SearchAdaptive(TeamDecisionRoot root, int transitionBudget, TimeSpan timeBudget,
        CancellationToken cancellation, Action<TeamSearchResult>? onImprovement, int? seed = null)
        => SearchConfigured(root, transitionBudget, timeBudget, cancellation, onImprovement,
            seed ?? Random.Shared.Next(), new TeamSearchOptions(), null, SearchSeedSequence.BlockSize);

    internal static TeamSearchResult SearchConfigured(TeamDecisionRoot root, int transitionBudget, TimeSpan timeBudget,
        CancellationToken cancellation, Action<TeamSearchResult>? onImprovement, int seed, TeamSearchOptions options,
        TeamAction[]? incumbent, int seedCount, SearchLaneBudget.Lane? lane = null, Action? poll = null)
        // Keep the entry point used by installations with the previous worker.
        => SearchConfigured(root, transitionBudget, timeBudget, cancellation, onImprovement, seed,
            options, incumbent, seedCount, lane, poll, null);

    internal static TeamSearchResult SearchConfigured(TeamDecisionRoot root, int transitionBudget, TimeSpan timeBudget,
        CancellationToken cancellation, Action<TeamSearchResult>? onImprovement, int seed, TeamSearchOptions options,
        TeamAction[]? incumbent, int seedCount, SearchLaneBudget.Lane? lane, Action? poll, Action<int>? reportWork)
    {
        if (root.Boundary != null)
            return new([], [], root.Boundary, false, false, 0) { BoundaryKind = TeamBoundaryKind.UnsupportedSemantic };
        static TeamSearchResult Exhausted(int nodes) => new([], [], "搜索预算已用完，保留已评估路线", false, false, nodes)
        {
            BoundaryKind = TeamBoundaryKind.BudgetExhausted,
            Exploration = default(TeamExplorationStats).Add(TeamBoundaryKind.BudgetExhausted)
        };
        if (transitionBudget <= 0 || timeBudget <= TimeSpan.Zero || cancellation.IsCancellationRequested)
            return Exhausted(0);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int explored = 0;
        int initialLimit = lane?.Limit ?? transitionBudget;
        TeamSearchResult? exact = null;
        if (root.FixedEndgame is { } endgame && !options.PotionDirectives.Any(d => d.Directive == SolverPotionDirective.Force))
        {
            var attempt = TeamEndgameProof.Solve(endgame, Math.Min(192, Math.Max(1, initialLimit / 8)),
                () => cancellation.IsCancellationRequested || clock.Elapsed >= timeBudget);
            explored = attempt.Nodes;
            if (attempt.Complete && attempt.Route == null && endgame.MustWinNow)
                return new([], [], null, true, false, explored)
                { Verdict = Api.CombatVerdict.ProvenUnwinnable, Proof = "team-fixed-endgame", Terminal = false };
            if (attempt.Route is { } route && TeamPotionSearch.TryReplayDetailed(root, route, out var members,
                    out bool won, out bool terminal, cancellation) && won && terminal)
            {
                exact = new(route, members, null, false, true, explored)
                { Terminal = true, RemainingEnemyHp = 0, EffectiveEnemyHp = 0 };
                onImprovement?.Invoke(exact);
                incumbent = route;
            }
        }
        if (exact == null && root.ReviewedEndgame && root.NativeRoot is { } closed &&
            root.Seats.Length <= 4 && closed.SmallHand && explored < initialLimit &&
            !options.PotionDirectives.Any(d => d.Directive == SolverPotionDirective.Force) && clock.Elapsed < timeBudget)
        {
            var remaining = timeBudget - clock.Elapsed;
            if (remaining <= TimeSpan.Zero) return Exhausted(explored);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            stop.CancelAfter(remaining);
            try
            {
                var tree = TeamEndgameProof.Explore(closed, Math.Min(64, (initialLimit - explored) / 8), stop.Token,
                    () => clock.Elapsed >= timeBudget);
                explored += tree.Nodes;
                if (tree.Complete && tree.Route == null)
                    return new([], [], null, true, false, explored)
                    { Verdict = Api.CombatVerdict.ProvenUnwinnable, Proof = "team-exhaustive-endgame" };
                if (tree.Route is { } route && TeamPotionSearch.TryReplayDetailed(root, route, out var members,
                    out bool won, out bool terminal, stop.Token) && won && terminal)
                {
                    exact = new(route, members, null, false, true, explored)
                    { Terminal = true, RemainingEnemyHp = 0, EffectiveEnemyHp = 0 };
                    onImprovement?.Invoke(exact);
                    incumbent = route;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        if (clock.Elapsed >= timeBudget || explored >= transitionBudget)
            return exact ?? Exhausted(explored);
        var result = TeamPotionSearch.Search(root, transitionBudget - explored, timeBudget - clock.Elapsed,
            cancellation, onImprovement, seed, options, incumbent, seedCount, lane, explored, poll, reportWork);
        explored += result.Transitions;
        var archive = new TeamExitCandidates();
        foreach (var exit in result.ExitCandidates) archive.Offer(exit);
        if (result.Won && result.Complete && root.NativeRoot is { } branch)
        {
            // A zero-cost optimum may stop ILS immediately. Spend only the remaining original
            // budget to check a different per-seat bottle policy, leaving the primary route intact.
            int offset = result.SeedsConsumed;
            foreach (var bottle in branch.AvailableBottles)
            {
                var remaining = timeBudget - clock.Elapsed;
                if (explored >= transitionBudget || remaining <= TimeSpan.Zero || offset >= seedCount) break;
                if (options.PotionDirectives.Any(d => d.Matches(bottle.ActorId, bottle.Slot, bottle.PotionId) &&
                        d.Directive != SolverPotionDirective.Smart)) continue;
                bool used = result.Actions.Any(a => a.Kind == "Potion" && bottle.Matches(a.ActorId, a.Slot, a.ItemId));
                var alternate = bottle with { Directive = used ? SolverPotionDirective.Disabled : SolverPotionDirective.Force };
                var directives = options.PotionDirectives.Where(d => !d.Matches(bottle.ActorId, bottle.Slot, bottle.PotionId))
                    .Append(alternate).ToArray();
                var other = TeamPotionSearch.Search(root, transitionBudget - explored, remaining, cancellation,
                    null, SearchSeedSequence.Advance(seed, offset), options with { PotionDirectives = directives },
                    null, seedCount - offset, lane, explored, poll, reportWork);
                offset += other.SeedsConsumed;
                result = result with { Exploration = result.Exploration + other.Exploration };
                explored += other.Transitions;
                foreach (var exit in other.ExitCandidates) archive.Offer(exit);
                if (archive.All.Length >= 4) break;
            }
        }
        return result with { Transitions = explored, ExitCandidates = archive.All };
    }
}
