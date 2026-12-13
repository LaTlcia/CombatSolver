using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

// Each trajectory is a chain of independent simulation snapshots. Mutating an action
// discards its suffix; only improvements evaluated at the same root reach the UI.
internal static partial class TeamPotionSearch
{
    private sealed record Step(TeamNativePotionBranch State, TeamAction[] Actions, int Phase,
        TeamMemberOutcome[] Members)
    {
        internal int Loss { get; } = Members.Sum(m => m.HpLost);
        internal int Deaths { get; } = Members.Count(m => m.HpAfter <= 0);
        internal int Potions { get; } = Members.Sum(m => m.PotionsUsed.Length);
        internal bool Terminal => State.Simulator.TerminalStamp.HasValue || State.Won || Deaths == Members.Length;
        internal bool IsEnd => Actions.Length != 0 && Actions[0].Kind == "End";
        internal int Visits;
        internal bool Alternatives { get; set; }
        internal double Guidance { get; set; }
        internal TeamBoundaryKind Stop { get; set; }
        internal int EffectiveEnemyHp { get; } = State.EffectiveEnemyHp;

        // A verified win beats a prefix. Within winning outcomes the objective is
        // survivors, accumulated damage, bottles, then earliest kill phase.
        internal (int Tier, int Deaths, long Primary, int Secondary, int Last, int Phase) Rank =>
            TeamAdviceSearch.RankOutcome(State.Won, Terminal, Deaths, Loss, Potions, EffectiveEnemyHp, Phase, State.HopperAllowance,
                State.Won && TeamHopperRoutes.Lost(State.HopperForecast));
    }

    internal static TeamSearchResult Search(TeamDecisionRoot root, int transitionBudget, TimeSpan timeBudget,
        CancellationToken cancellation, Action<TeamSearchResult>? onImprovement, int seed, TeamSearchOptions searchOptions,
        TeamAction[]? winningActions, int seedCount, SearchLaneBudget.Lane? lane = null, int priorWork = 0,
        Action? poll = null, Action<int>? reportWork = null)
    {
        if (root.Pending != null)
            return SearchPending(root, transitionBudget, timeBudget, cancellation, onImprovement, seed,
                searchOptions, winningActions, seedCount, lane, priorWork, poll, reportWork);
        var initial = root.NativeRoot ?? throw new InvalidOperationException("Missing frozen team root.");
        using var isolated = SimulationNotificationIsolation.Enter();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeBudget);
        var role = lane == null ? searchOptions.OpeningRole : (IlsRole)lane.Index;
        var options = new IlsOptions(seed) { Role = role };
        var cache = searchOptions.UseActionCache ? new TeamActionCache() : new TeamActionCache(0);
        initial = initial.ForSearch(searchOptions, cache);
        var first = new Step(initial, [], 0, initial.Members());
        var forced = searchOptions.PotionDirectives.Where(d => d.Directive == SolverPotionDirective.Force).ToArray();
        var exits = new TeamExitCandidates();
        TeamHopperRoutes? hopperRoutes = null;
        var standard = new TeamRolloutPolicy();
        bool tactics = lane is not { Index: 0, LaneCount: > 1 };
        var sampler = tactics && !CombatValueGuidance.DisableForEvaluation
            ? new TeamTacticalSampling(role != IlsRole.Conserve, forced) : null;
        int jointMutations = 0, boundaryRestarts = 0, boundaryTransitions = 0;
        var restartCache = new TeamActionCache(0);
        const int initialBatch = 48;
        // Shape follows the role even during a disabled-guidance comparison.
        // Grow only for high-branching parents; retain storage within this search.
        bool guidedRole = role is IlsRole.Rescue or IlsRole.Conserve;
        int batchSize = guidedRole ? 512 : initialBatch;
        var pending = new List<(Step Child, double Base, double? Mutation)>(initialBatch);
        var guidance = guidedRole ? new (TeamNativePotionBranch Child, TeamAction[] Actions)[initialBatch] : null;
        // Only publishedBest crosses the survival/refinement boundary. Each refinement
        // restart learns its own trajectory and pruning bound from the frozen position.
        List<Step>? publishedBest = null, survivalReference = null, refinementIncumbent = null;
        List<Step>? survivalIncumbent = null, phaseBest = null, failed = null;
        List<Step> path = [first];
        int refinementStart = (seedCount + 1) / 2;
        int seedIndex = 0, lastSeed = seed;
        var random = new Random(seed);
        int attempt = 0, stalled = 0, transitions = 0, restarts = 0, backtracks = 0;
        int granted = lane == null ? transitionBudget : Math.Min(transitionBudget, lane.Limit - priorWork);
        bool AtLimit()
        {
            if (transitions < granted) return false;
            if (lane == null || transitions >= transitionBudget) return true;
            granted = Math.Min(transitionBudget, lane.LimitFor(priorWork + transitions) - priorWork);
            return transitions >= granted;
        }
        int previousAttempts = 0, refinementRestarts = 0;
        int repairs = 0, restoredSteps = 0, phaseLimits = 0, actionLimits = 0, valueCuts = 0;
        int lastImprovement = 0;
        int actionLimit = searchOptions.MaxActionsPerSeat * first.Members.Length;
        bool refineLoss = false, proved = false, restartFromRoot = false;
        int omissionTrials = 8;
        Step? lastPotionWin = null;
        TeamExplorationStats exploration = default;
        TeamBoundaryKind encountered = default;
        TeamSearchResult Result(bool finished)
        {
            var last = publishedBest?[^1];
            bool exhausted = finished && !proved && (deadline.IsCancellationRequested || transitions >= granted);
            var limit = last?.Stop ?? encountered;
            var kind = last?.Terminal == true || proved ? TeamBoundaryKind.None
                : (limit & TeamBoundaryKind.InterleavingConflict) != 0 ? TeamBoundaryKind.InterleavingConflict
                : (limit & TeamBoundaryKind.UnsupportedSemantic) != 0 ? TeamBoundaryKind.UnsupportedSemantic
                : (limit & TeamBoundaryKind.ChoiceSamplingLimited) != 0 ? TeamBoundaryKind.ChoiceSamplingLimited
                : exhausted || limit == TeamBoundaryKind.BudgetExhausted ? TeamBoundaryKind.BudgetExhausted
                : TeamBoundaryKind.None;
            string? reason = kind switch
            {
                TeamBoundaryKind.InterleavingConflict => "多席选牌的结算顺序尚未确定",
                TeamBoundaryKind.UnsupportedSemantic => "后续效果尚未实现",
                TeamBoundaryKind.ChoiceSamplingLimited => "选牌组合仅检查了部分样本",
                TeamBoundaryKind.BudgetExhausted => "搜索预算已用完，保留已评估路线",
                _ => null
            };
            return new(publishedBest?.SelectMany(s => s.Actions).ToArray() ?? [], last?.Members ?? [], reason,
                proved, last?.State.Won == true, transitions)
            { BoundaryKind = kind, Exploration = exhausted ? exploration.Add(TeamBoundaryKind.BudgetExhausted) : exploration,
                LastSeed = lastSeed, SeedsConsumed = seedIndex + 1, RefinementRestarts = refinementRestarts,
                HopperRoot = initial.HopperAllowance.HasValue ? root.Fingerprint : null, HopperAllowance = initial.HopperAllowance, HopperRoutes = hopperRoutes, HopperForecast = last != null ? HopperTheftForecast.FromBranch(last.State.Simulator) : null, ExitCandidates = exits.All, Terminal = last?.Terminal ?? false, RemainingEnemyHp = last?.State.EnemyHp ?? int.MaxValue, EffectiveEnemyHp = last?.EffectiveEnemyHp, TurnsAdvanced = last?.Phase ?? 0, Restarts = restarts, Rollouts = previousAttempts + attempt, FailureBacktracks = backtracks,
                JointMutations = jointMutations, BoundaryRestarts = boundaryRestarts, BoundaryTransitions = boundaryTransitions,
                PolicyRows = sampler?.PolicyRows ?? 0, ActionsDeferred = sampler?.ActionsDeferred ?? 0,
                ChoiceRows = sampler?.ChoiceRows ?? 0, ChoicesDeferred = sampler?.ChoicesDeferred ?? 0,
                WinningRouteRepairs = repairs, ValueCuts = valueCuts, RestoredSteps = restoredSteps, ActionLimitHits = actionLimits,
                PhaseLimitHits = phaseLimits, CacheHits = cache.Hits, CachePeakEntries = cache.PeakEntries, BranchForks = cache.Forks + restartCache.Forks };
        }
        bool ReachedMinimum(Step win) =>
            win.State.Won && win.Deaths == 0 && win.Loss == 0 && win.Potions == forced.Length && win.Phase == 0 &&
            (!win.State.HopperAllowance.HasValue || !TeamHopperRoutes.Lost(win.State.HopperForecast) &&
                hopperRoutes is { Escape: not null, Recovery: not null });

        void Observe(Step step)
        {
            if (!step.Terminal && !step.IsEnd && !step.State.LastActionAdvancedPhase) return;
            // A casualty win can displace an all-alive prefix in the published ranking.
            // Keep a separate mutation source for saving all seats.
            List<Step>? survivorPath = null;
            if (!refineLoss && step.Deaths == 0 && (!step.Terminal || step.State.Won) &&
                (survivalReference == null || step.Rank.CompareTo(survivalReference[^1].Rank) < 0))
                survivalReference = survivorPath = [.. path, step];
            bool betterWitness = false;
            if (step.State.Won && step.State.HopperAllowance.HasValue)
            {
                bool lost = TeamHopperRoutes.Lost(step.State.HopperForecast);
                betterWitness = TeamHopperRoutes.Improves(hopperRoutes, step.Deaths, lost, step.Loss);
                if (betterWitness)
                    hopperRoutes = TeamHopperRoutes.Add(hopperRoutes, step.Deaths, lost,
                        new(step.Loss, path.SelectMany(s => s.Actions).Concat(step.Actions).ToArray()));
            }
            if (step.State.Won)
            {
                var belt = step.State.BeltIdentity;
                var resources = step.State.ExitResources;
                if (exits.CanOffer(belt, resources))
                    exits.Offer(new(path.SelectMany(s => s.Actions).Concat(step.Actions).ToArray(), step.Members, belt, resources));
            }
            if (phaseBest != null && step.Rank.CompareTo(phaseBest[^1].Rank) >= 0)
            {
                if (betterWitness && publishedBest != null)
                {
                    proved = ReachedMinimum(publishedBest[^1]);
                    onImprovement?.Invoke(Result(false));
                }
                return;
            }
            phaseBest = survivorPath ?? [.. path, step];
            if (publishedBest != null && step.Rank.CompareTo(publishedBest[^1].Rank) >= 0) return;
            publishedBest = phaseBest;
            lastImprovement = transitions;
            // A forced bottle counts toward the minimum number of uses in every valid victory.
            proved = ReachedMinimum(step);
            onImprovement?.Invoke(Result(false));
        }

        try
        {
            if (first.Terminal)
            {
                if (forced.Length == 0) { publishedBest = [first]; proved = true; }
                else return Result(true) with { Boundary = "未找到满足强制用药的终局路线" };
            }
            else if (winningActions is { Length: > 0 } &&
                TeamPotionPolicy.AllowsResult(searchOptions.PotionDirectives, winningActions, terminal: true))
            {
                var restored = RestoreWinningRoute(root, first, winningActions, deadline.Token);
                if (restored != null)
                {
                    survivalIncumbent = phaseBest = publishedBest = restored;
                    if (restored[^1].Deaths == 0) survivalReference = restored;
                    var win = restored[^1];
                    restoredSteps = restored.Count - 1;
                    if (win.State.HopperAllowance.HasValue)
                        hopperRoutes = TeamHopperRoutes.Add(null, win.Deaths, TeamHopperRoutes.Lost(win.State.HopperForecast), new(win.Loss, winningActions));
                    proved = ReachedMinimum(win);
                    onImprovement?.Invoke(Result(false));
                }
            }
            while (!proved && !AtLimit())
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (!refineLoss && omissionTrials > 0 && publishedBest is { Count: > 1 } && publishedBest[^1] is { Potions: > 0 } spendWin &&
                    spendWin.State.Won && !ReferenceEquals(spendWin, lastPotionWin))
                {
                    lastPotionWin = spendWin;
                    var kept = TryConserveTeamPotion(root, publishedBest, searchOptions, granted,
                        ref transitions, ref omissionTrials, deadline.Token);
                    if (kept != null && kept[^1].Rank.CompareTo(publishedBest[^1].Rank) < 0)
                    {
                        survivalIncumbent = phaseBest = publishedBest = kept;
                        if (kept[^1].Deaths == 0) survivalReference = kept;
                        var last = kept[^1];
                        var actions = kept.SelectMany(s => s.Actions).ToArray();
                        exits.Offer(new(actions, last.Members, last.State.BeltIdentity, last.State.ExitResources));
                        proved = ReachedMinimum(last);
                        onImprovement?.Invoke(Result(false));
                        continue;
                    }
                    if (AtLimit()) break;
                }
                int style = refineLoss ? (attempt + seedIndex) % 3 : attempt % 3;
                if (role == IlsRole.Rescue && attempt % 4 != 3) style = 0;
                if (role == IlsRole.Conserve && style == 2) style = 0;
                TeamAction[]? displaced = null;
                var reference = refineLoss ? refinementIncumbent
                    : restartFromRoot || survivalIncumbent == null ? null : (attempt % 4) switch
                {
                    1 => failed ?? survivalIncumbent,
                    2 => survivalReference ?? phaseBest ?? survivalIncumbent,
                    _ => survivalIncumbent
                };
                // Let a newly found victory settle before diverting some trials to loss repair.
                // A verified win received from another slice can be improved immediately.
                var repairSource = refineLoss ? refinementIncumbent : publishedBest;
                bool repair = repairSource is { Count: > 1 } && repairSource[^1].State.Won && repairSource[^1].Deaths == 0
                    && (restoredSteps != 0 || transitions - lastImprovement >= Math.Min(4000, transitionBudget / 10))
                    && attempt % (role == IlsRole.Conserve ? 2 : 3) == 0;
                if (restartFromRoot) repair = false;
                restartFromRoot = false;
                if (repair) reference = repairSource;
                if (!refineLoss && !repair && reference != survivalIncumbent && reference is { Count: > 1 } && !reference.Any(s => s.Alternatives))
                    reference = survivalIncumbent;
                // A bounded independent rollout gets a fresh simulator, cache,
                // RNG and end-cost table. Only settled results reach Observe.
                int slice = Math.Min(2048, Math.Min(granted - transitions, granted / 8 - boundaryTransitions));
                var source = repairSource ?? survivalReference ?? reference;
                var restart = tactics && slice >= 32 && boundaryRestarts < 2 &&
                    (stalled >= 2 || repair && source?[^1].Loss > 0)
                    ? RestartBoundary(source, searchOptions, restartCache, boundaryRestarts) : null;
                var rolloutPolicy = restart == null ? standard : new TeamRolloutPolicy();
                var trajectory = random;
                int stop = int.MaxValue;
                if (restart != null)
                {
                    boundaryRestarts++;
                    trajectory = new Random(random.Next());
                    path = restart;
                    style = boundaryRestarts == 1 ? 0 : 2;
                    stop = transitions + slice;
                }
                else if (reference is { Count: > 1 })
                {
                    int cut = role != IlsRole.Primary && (attempt + (int)role) % 4 == 0
                        ? ValueCut(reference, searchOptions.MaxPhases, actionLimit) : -1;
                    if (cut >= 0) valueCuts++;
                    else if (role == IlsRole.Explore) cut = random.Next(reference.Count - 1);
                    else
                    {
                        cut = repair ? ChooseRepairCut(reference, random, searchOptions.MaxPhases, actionLimit)
                            : refineLoss ? -1 : FailureCut(reference, random, attempt);
                        if (cut >= 0 && repair) repairs++;
                        else if (cut >= 0) backtracks++;
                        else cut = AdaptiveIlsSchedule.ChooseCut(reference, random, attempt,
                            static s => s.Loss, static s => s.Phase);
                    }
                    if (!reference[cut].Alternatives || cut >= actionLimit || reference[cut].Phase >= searchOptions.MaxPhases)
                    {
                        var mutable = Enumerable.Range(0, Math.Min(actionLimit, reference.Count - 1))
                            .Where(i => reference[i].Alternatives && reference[i].Phase < searchOptions.MaxPhases).ToArray();
                        if (mutable.Length == 0) break;
                        cut = mutable[random.Next(mutable.Length)];
                    }
                    displaced = reference[cut + 1].Actions;
                    path = reference.GetRange(0, cut + 1);
                }
                else path = [first];
                int joint = tactics && displaced != null && attempt % 3 != 0 ? 2 + (attempt & 1) : 0;
                int jointStart = path.Count;
                int before = transitions;
                bool OutOfWork() => transitions >= stop || AtLimit();
                while (!proved && !path[^1].Terminal && path.Count <= actionLimit
                    && path[^1].Phase < searchOptions.MaxPhases && !OutOfWork())
                {
                    var parent = path[^1];
                    Step? chosen = null, alternate = null;
                    int count = 0;
                    double score = double.NegativeInfinity, alternateScore = double.NegativeInfinity;
                    void Consider(Step child, double value, double? mutation, double extra)
                    {
                        if (value + extra > score) { chosen = child; score = value + extra; }
                        if (mutation is double other && other + extra > alternateScore)
                        { alternate = child; alternateScore = other + extra; }
                    }
                    void RankBatch()
                    {
                        if (pending.Count == 0) return;
                        Span<double> adjustment = stackalloc double[guidance == null ? 0 : pending.Count];
                        if (guidance != null)
                        {
                            // Keep the initial conservation line intact as a low-loss
                            // incumbent. Guide its repairs and the survival lane.
                            if (role == IlsRole.Conserve && attempt == 0 && seedIndex == 0) adjustment.Clear();
                            else CombatValueGuidance.RankTeam(parent.State, guidance.AsSpan(0, pending.Count),
                                adjustment, (int)role);
                        }
                        for (int i = 0; i < pending.Count; i++)
                        {
                            var item = pending[i];
                            if (guidance != null) item.Child.Guidance = adjustment[i];
                            double pressure = rolloutPolicy.Pressure(parent.State, item.Child.State,
                                parent.EffectiveEnemyHp - item.Child.EffectiveEnemyHp, pending.Count >= 16);
                            Consider(item.Child, item.Base, item.Mutation,
                                guidance == null ? pressure : pressure + adjustment[i]);
                        }
                        if (guidance != null) Array.Clear(guidance, 0, pending.Count);
                        pending.Clear();
                    }
                    parent.State.BeginExpansion();
                    sampler?.Begin(parent.Visits++);
                    foreach (var next in Candidates(parent, deadline.Token, trajectory, sampler))
                    {
                        transitions++;
                        if ((transitions & 31) == 0)
                        {
                            poll?.Invoke();
                            reportWork?.Invoke(priorWork + transitions);
                        }
                        if (forced.Length != 0 && next.Terminal && forced.Any(rule => !next.State.ExplicitlyUsed(rule)))
                        {
                            if (OutOfWork()) break;
                            continue;
                        }
                        count++;
                        Observe(next);
                        if (next.IsEnd) rolloutPolicy.ObserveEnd(parent.State, next.State);
                        // Recorded cumulative damage and spent bottles cannot be undone by later healing or refills.
                        // A complete all-survivor victory is the only incumbent that justifies this bound.
                        var bound = phaseBest;
                        if (!initial.HopperAllowance.HasValue && bound?[^1] is { Deaths: 0 } winner && winner.State.Won &&
                            (next.Loss > winner.Loss || next.Loss == winner.Loss && next.Potions > winner.Potions))
                        {
                            if (OutOfWork()) break;
                            continue;
                        }
                        double utility = Utility(parent, next, style);
                        if (!next.Terminal && !next.IsEnd)
                        {
                            utility = rolloutPolicy.Score(parent.State, next.State, next.Actions, style, utility, role, out bool idle);
                            if (idle && !forced.Any(d => d.Matches(next.Actions[0].ActorId, next.Actions[0].Slot, next.Actions[0].ItemId)))
                            {
                                // Keep the legal edge available to replay and forced probes.
                                // A voluntary temporary buff with no payable hit is pure spend.
                                if (OutOfWork()) break;
                                continue;
                            }
                            utility += sampler?.Prior(next.Actions[0]) ?? 0;
                            if (role == IlsRole.Conserve && !next.State.LastActionAdvancedPhase)
                                utility -= 12d * (next.Potions - parent.Potions) + 3d * (next.Loss - parent.Loss);
                        }
                        if (forced.Length != 0 && next.Actions[0] is { Kind: "Potion" } used &&
                            forced.Any(rule => rule.Matches(used.ActorId, used.Slot, used.ItemId) && !parent.State.ExplicitlyUsed(rule)))
                            utility += style == 0 ? 24 : style == 2 ? 8 : 0;
                        if (role == IlsRole.Explore) utility += SearchNoise(trajectory, 5);
                        else if (attempt != 0 || refineLoss) utility += SearchNoise(trajectory, style == 1 ? 3 : 1.3);
                        double? mutation = JointMutation(parent, next, joint, displaced, utility, trajectory);
                        if (next.Terminal || next.IsEnd || next.State.LastActionAdvancedPhase)
                        {
                            RankBatch(); // Preserve first-in-order ties without packing boundary states.
                            Consider(next, utility, mutation, 0);
                        }
                        else
                        {
                            if (guidance != null)
                            {
                                if (pending.Count == guidance.Length)
                                {
                                    pending.Capacity = Math.Min(batchSize, 2 * guidance.Length);
                                    Array.Resize(ref guidance, pending.Capacity);
                                }
                                guidance[pending.Count] = (next.State, next.Actions);
                            }
                            pending.Add((next, utility, mutation));
                            if (pending.Count == batchSize) RankBatch();
                        }
                        if (proved || OutOfWork()) break;
                    }
                    RankBatch();
                    parent.Alternatives |= count > 1;
                    var limits = parent.State.Limits;
                    if (limits != TeamBoundaryKind.None)
                    {
                        exploration = exploration.Add(limits);
                        encountered |= limits;
                    }
                    parent.Stop = count == 0 ? limits : TeamBoundaryKind.None;
                    if (chosen?.State.Won != true) chosen = alternate ?? chosen;
                    displaced = null;
                    if (chosen == null) break;
                    if (joint > 0)
                    {
                        if (chosen.Phase != parent.Phase || alternate == null) joint = 0;
                        else
                        {
                            if (path.Count == jointStart + 1) jointMutations++;
                            joint--;
                        }
                    }
                    path.Add(chosen);
                }
                if (restart != null) boundaryTransitions += transitions - before;
                if (!path[^1].Terminal && !AtLimit() &&
                    (path[^1].Phase >= searchOptions.MaxPhases || path.Count > actionLimit))
                {
                    if (path[^1].Phase >= searchOptions.MaxPhases) phaseLimits++;
                    if (path.Count > actionLimit) actionLimits++;
                    path[^1].Stop = TeamBoundaryKind.BudgetExhausted;
                    encountered |= TeamBoundaryKind.BudgetExhausted;
                    exploration = exploration.Add(TeamBoundaryKind.BudgetExhausted);
                }
                if (!refineLoss && path[^1].Deaths != 0) failed = path;
                var incumbent = refineLoss ? refinementIncumbent : survivalIncumbent;
                var proposal = refineLoss && phaseBest?[^1].State.Won == true ? phaseBest : path;
                if (incumbent == null || BetterReference(proposal[^1], incumbent[^1]))
                {
                    incumbent = proposal;
                    if (refineLoss) refinementIncumbent = proposal;
                    else survivalIncumbent = proposal;
                    stalled = 0;
                }
                else stalled++;
                if (transitions == before) break;
                attempt++;
                if (stalled >= Math.Min(options.StallLimit, Math.Max(4, incumbent[^1].Phase + 2)) &&
                    !proved && !AtLimit())
                {
                    bool enter = !refineLoss && publishedBest?[^1] is { Deaths: 0 } win && win.State.Won;
                    int next = enter ? refinementStart : seedIndex + 1;
                    if (next >= (enter || refineLoss ? seedCount : refinementStart)) break;
                    refineLoss |= enter;
                    if (refineLoss)
                    {
                        refinementRestarts++;
                        previousAttempts += attempt;
                        attempt = 0;
                        refinementIncumbent = phaseBest = failed = null;
                    }
                    restartFromRoot = true;
                    restarts++;
                    seedIndex = next;
                    lastSeed = SearchSeedSequence.Advance(seed, seedIndex);
                    random = new Random(lastSeed);
                    stalled = 0;
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested &&
            (!cancellation.IsCancellationRequested || lane != null)) { }
        // A preempted local lane returns its exact charge before the coordinator
        // propagates cancellation. Standalone searches retain their original API.
        if (lane == null) cancellation.ThrowIfCancellationRequested();
        return Result(true);
    }

    private static bool BetterReference(Step candidate, Step current)
    {
        if (candidate.State.Won || current.State.Won)
            return candidate.Rank.CompareTo(current.Rank) < 0;
        // Guide an unfinished search by how close it came to clearing every form.
        // The separately published incumbent still uses the verified team objective.
        return (candidate.EffectiveEnemyHp, candidate.Deaths, candidate.Loss)
            .CompareTo((current.EffectiveEnemyHp, current.Deaths, current.Loss)) < 0;
    }

    private static double SearchNoise(Random random, double scale)
        => -scale * Math.Log(-Math.Log(Math.Max(double.Epsilon, random.NextDouble())));

    // Reopen the parent of a poor nonterminal edge. A restored prefix or disabled
    // guidance has no value, so ordinary failure/repair cuts retain their turn.
    private static int ValueCut(List<Step> path, int maxPhases, int maxActions)
    {
        int best = -1;
        double lowest = 0;
        for (int i = 0; i < path.Count - 1 && i < maxActions; i++)
        {
            if (!path[i].Alternatives || path[i].Phase >= maxPhases) continue;
            double value = path[i + 1].Guidance;
            if (value >= lowest) continue;
            lowest = value;
            best = i;
        }
        return best;
    }

    private static int FailureCut(List<Step> path, Random random, int attempt)
    {
        if (attempt % 4 == 0) return -1;
        int death = path.FindIndex(1, s => s.Deaths > path[0].Deaths);
        if (death < 1) return -1;
        int victim = Array.FindIndex(path[death].Members, m => m.HpAfter == 0 &&
            path[death - 1].Members.Any(before => before.PlayerId == m.PlayerId && before.HpAfter > 0));
        if (victim < 0) return -1;
        int cut = -1;
        double total = 0;
        for (int i = 0; i < death; i++)
        {
            if (!path[i].Alternatives) continue;
            var action = path[i + 1].Actions[0];
            int age = path[death].Phase - path[i].Phase;
            double weight = age <= 2 ? 2 : .1;
            if (action.Kind == "Potion") weight += 6;
            if (action.ActorId == path[death].Members[victim].PlayerId && age <= 2) weight += 2;
            if (path[i + 1].Members[victim].HpLost > path[i].Members[victim].HpLost)
                weight += 5;
            total += weight;
            if (random.NextDouble() * total < weight) cut = i;
        }
        return cut;
    }

    private static double Utility(Step previous, Step next, int style)
    {
        if (next.State.Won) return 1e10 - next.Deaths * 1e7 - next.Loss * 1e3 - next.Potions;
        if (next.Terminal) return -1e10;
        double damage = previous.EffectiveEnemyHp - next.EffectiveEnemyHp;
        double defense = 0;
        var state = next.State.Simulator.State;
        foreach (var player in state.CombatState.Players)
        {
            var actor = state.GetCreature(player.Creature);
            var before = previous.State.Simulator.State.GetCreature(player.Creature);
            defense += (Math.Min(actor.Block, 24) - Math.Min(before.Block, 24)) * (actor.CurrentHp <= 12 ? 2 : 1);
        }
        int bottles = next.Potions - previous.Potions;
        // Only compare candidate actions at one parent. An End can be selected as a
        // perturbation even if cards are playable, e.g. to preserve a retained card.
        return damage * (style == 1 ? 2 : 1) + defense * (style == 0 ? 1.5 : .7)
            - (next.Deaths - previous.Deaths) * 1e6 - (next.Loss - previous.Loss) * 4
            - bottles * (style == 2 ? .25 : 4) - (next.IsEnd ? 15 : 0);
    }

    private static IEnumerable<Step> Candidates(Step parent, CancellationToken token, Random random,
        ITeamSampling? sampler)
    {
        var ids = parent.State.EndingPlayers();
        if (ids.Length == 0) yield break;
        IEnumerable<Step> PhaseEdges()
        {
            foreach (var (choices, nextPhase) in parent.State.SampleEndRound(token, random, sampler))
            {
                var ends = Ends(ids);
                ends[^1] = ends[^1] with { Choices = choices };
                yield return new(nextPhase, ends, parent.Phase + 1, nextPhase.Members());
            }
        }
        IEnumerable<Step> SeatEdges(ulong id)
        {
            foreach (var (action, child) in parent.State.SampleActions(token, id, random, sampler))
                yield return new(child, [action], parent.Phase + (child.LastActionAdvancedPhase ? 1 : 0), child.Members());
        }
        // A large choice product during the enemy phase must also share this
        // node budget with card and potion alternatives from every active seat.
        var enumerators = ids.Select(id => SeatEdges(id).GetEnumerator()).ToList();
        enumerators.Insert(0, PhaseEdges().GetEnumerator());
        try
        {
            while (enumerators.Count > 0)
            {
                for (int i = 0; i < enumerators.Count;)
                {
                    var sequence = enumerators[i];
                    if (!sequence.MoveNext()) { sequence.Dispose(); enumerators.RemoveAt(i); continue; }
                    i++;
                    yield return sequence.Current;
                }
            }
        }
        finally { foreach (var sequence in enumerators) sequence.Dispose(); }
    }

    private static TeamAction[] Ends(ulong[] actors) => actors.Select(id => new TeamAction(id, "End", "", null)).ToArray();

    internal static bool TryReplay(TeamDecisionRoot root, IReadOnlyList<TeamAction> actions, out TeamMemberOutcome[] outcomes,
        CancellationToken cancellation = default) => TryReplayDetailed(root, actions, out outcomes, out _, out _, cancellation);

    internal static bool TryReplayDetailed(TeamDecisionRoot root, IReadOnlyList<TeamAction> actions, out TeamMemberOutcome[] outcomes,
        out bool won, out bool terminal, CancellationToken cancellation = default, Action<HopperTheftForecast?>? forecast = null,
        TeamChoiceTokens? plans = null, Action<int, int, int>? rank = null)
        => Replay(root, actions, false, out outcomes, out won, out terminal, out _, cancellation,
            forecast: forecast, plans: plans, rank: rank);

    internal static bool TryReplayFirstPhase(TeamDecisionRoot root, IReadOnlyList<TeamAction> actions,
        out TeamMemberOutcome[] outcomes, out int consumed, CancellationToken cancellation)
        => Replay(root, actions, true, out outcomes, out _, out _, out consumed, cancellation);

    internal static bool VisitRoute(TeamDecisionRoot root, IReadOnlyList<TeamAction> actions,
        CancellationToken cancellation, Action<TeamNativePotionBranch, TeamAction[], bool> visit)
        => Replay(root, actions, false, out _, out _, out _, out _, cancellation, visit: visit, initial: root.NativeRoot?.ForSearch(TeamSearchOptions.Default, null));

    private static bool Replay(TeamDecisionRoot root, IReadOnlyList<TeamAction> actions, bool firstPhaseOnly,
        out TeamMemberOutcome[] outcomes, out bool won, out bool terminal, out int consumed, CancellationToken cancellation,
        List<Step>? capture = null, Action<TeamNativePotionBranch, TeamAction[], bool>? visit = null,
        TeamNativePotionBranch? initial = null, Action<HopperTheftForecast?>? forecast = null,
        TeamChoiceTokens? plans = null, Action<int, int, int>? rank = null)
    {
        consumed = 0;
        outcomes = [];
        won = terminal = false;
        var state = capture == null ? initial ?? root.NativeRoot : capture[0].State;
        if (state == null || root.Boundary != null) return false;
        using var isolated = SimulationNotificationIsolation.Enter();
        bool ended = false;
        int phases = 0;
        for (int i = 0; i < actions.Count; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (state.Simulator.TerminalStamp.HasValue || state.Won || state.Members().All(p => p.HpAfter <= 0)) return false;
            var action = actions[i];
            if (i == 0 && root.Pending is { } prompt)
            {
                if (action.Kind != "Choice") return false;
                var settled = state.PendingSuccessors(prompt, cancellation, action).FirstOrDefault(s => Same(action, s.Action));
                if (settled.Branch == null) return false;
                plans?.RecordPrompt(settled.Branch);
                visit?.Invoke(state, [action], false);
                state = settled.Branch;
                consumed = 1;
                CaptureStep([action], false);
                continue;
            }
            if (action.Kind == "Choice") return false;
            ended = action.Kind == "End";
            if (ended)
            {
                var end = Ends(state.EndingPlayers());
                if (end.Length == 0 || actions.Count - i < end.Length) return false;
                var choices = actions[i + end.Length - 1].Choices;
                end[^1] = end[^1] with { Choices = choices };
                if (!end.Select((e, j) => Same(e, actions[i + j])).All(b => b)) return false;
                var completed = state.EndRoundSuccessors(cancellation, choices ?? []).FirstOrDefault().Branch;
                if (completed == null) return false;
                plans?.Record(i, completed, end: true);
                visit?.Invoke(state, end, true);
                i += end.Length - 1;
                state = completed;
                phases++;
                consumed = i + 1;
                CaptureStep(end, true);
                if (firstPhaseOnly) break;
                continue;
            }
            var next = state.Successors(cancellation, action).FirstOrDefault(s => Same(action, s.Action));
            if (next.Branch == null) return false;
            plans?.Record(i, next.Branch, end: false);
            visit?.Invoke(state, [action], next.Branch.LastActionAdvancedPhase);
            state = next.Branch;
            ended = state.LastActionAdvancedPhase;
            if (ended) phases++;
            consumed = i + 1;
            if (capture != null) CaptureStep([action], ended);
            if (firstPhaseOnly && ended) break;
        }
        won = state.Won;
        var members = state.Members();
        terminal = state.Simulator.TerminalStamp.HasValue || won || members.All(p => p.HpAfter <= 0);
        if (!terminal && !ended) return false;
        outcomes = members;
        plans?.Bind(actions);
        forecast?.Invoke(HopperTheftForecast.FromBranch(state.Simulator));
        rank?.Invoke(state.EnemyHp, state.EffectiveEnemyHp, phases);
        return true;

        void CaptureStep(TeamAction[] edge, bool advance)
        {
            if (capture == null) return;
            var parent = capture[^1];
            capture.Add(new(state, edge, parent.Phase + (advance ? 1 : 0), state.Members()));
        }
    }

    internal static bool SameRoute(TeamAction[] left, TeamAction[] right) => SameSequence(left, right);

    private static bool SameSequence(TeamAction[] left, TeamAction[] right)
        => left.Length == right.Length && left.Select((a, index) => Same(a, right[index])).All(match => match);

    private static bool Same(TeamAction left, TeamAction right)
        => left.ActorId == right.ActorId && left.Kind == right.Kind && left.ItemId == right.ItemId
            && left.TargetId == right.TargetId && left.Slot == right.Slot
            && (left.Choices ?? []).SequenceEqual(right.Choices ?? [], StringComparer.Ordinal);
}
