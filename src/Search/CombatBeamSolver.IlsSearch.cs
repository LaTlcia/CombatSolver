using System.Diagnostics;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private int EffectiveIlsNodeLimit
    {
        get
        {
            int limit = policy.PrimaryIlsNodeLimit?.Invoke() ?? _profile.MaxExpandedNodes;
            if (limit == 0 || policy.LocalLane is not { } lane) return limit;
            // The process portfolio reserves nodes from lane zero, independently
            // of the in-process pool. Include its debit in every admission check.
            int reserved = lane.Capacity - limit;
            return lane.LimitFor(_run.Expanded + reserved, _run.TransitionCount) - reserved;
        }
    }

    private bool _ilsActionBudgetReached;
    private WinCost? _provedIlsOptimum;

    private bool RunIls(List<SearchNode> initial, List<SearchNode> completed,
        Stopwatch clock, ref SearchNode fallback, Func<SearchNode, bool> hpTarget,
        Func<SearchNode, int, int, bool> beforeParent,
        Action<SearchNode, int, int> afterParent, Action<SearchNode> observeBoundary,
        out bool targetReached, out int turnLayers)
    {
        IlsOptions options = policy.Ils!;
        int activeSeed = options.Seed;
        int restarts = 0, attemptsBeforeStart = 0;
        var random = new Random(activeSeed);
        SearchNode[] roots = initial.ToArray();
        SearchNode[] playableRoots = roots.Where(node => !node.IsTerminal).ToArray();
        int rootSlot = -1;
        int fairOpeningVisits = 0, leadingSlot = -1;
        SearchNode? leadingOpeningResult = null;
        // Each opening choice owns its incumbent. Perturbing an incumbent never
        // changes its setup choices, even when the resulting action list is empty.
        List<SearchNode>?[]? openingIncumbents = playableRoots.Length > 1 ? new List<SearchNode>?[playableRoots.Length] : null;
        List<SearchNode>?[]? openingProbes = openingIncumbents == null ? null : new List<SearchNode>?[playableRoots.Length];
        int[]? openingExpansions = openingIncumbents == null ? null : new int[playableRoots.Length];
        int[]? extraOpeningVisits = openingIncumbents == null ? null : new int[playableRoots.Length];

        initial.Clear(); // The common Beam loop has no remaining frontier.
        bool anneal = false;
        int prefixEdges = 2048;
#if OFFLINE_SEARCH_EXPERIMENTS
        anneal = options.Anneal;
        if (options.SearchTurns) prefixEdges = 16384;
#endif
        bool usePrefixTree = !anneal && roots.Length == 1;
        // Reuse the exact generated edges of shallow opening prefixes across restarts.
        // This cache has no role in scheduling moves or proving a bound.
        IlsPrefixTree? openingCache = !anneal && playableRoots.Length > 1 ? new(false, prefixEdges) : null;
        bool collectProof = !policy.HopperRecoveryHpAllowance.HasValue && usePrefixTree && CanCertifyIlsRoot(roots[0])
            && (!options.LossFirst || (root.HasOnlyPostCombatHealing || root.InitialRemainingHealingUpperBound == 0 ||
                root.InitialPruningHealingUpperBound == 0)
                && root.InitialPlayerMaxHp - root.InitialPlayerHp >= root.PostCombatRelicHeal.UnconditionalHeal);
        IlsPrefixTree? tree = usePrefixTree ? new(collectProof, prefixEdges) : null;
#if OFFLINE_SEARCH_EXPERIMENTS
        TurnSearch? turns = options.SearchTurns ? new(roots.Single(), options) : null;
        var completeTurnParents = new HashSet<SearchNode>(ReferenceEqualityComparer.Instance);
#endif
        IlsMoveSchedule? schedule = null;
        int cacheHits = 0, certificateExpansions = 0, proofAttempts = 0;
        bool exhausted = false, certified = false;
        int? lossFloor = null, earliestTurn = null;
        bool lossTargetReached = false;
        SearchNode? bestWitness = null, lastProbeWitness = null;
        int lastProbeSize = 0;
        List<SearchNode>? current = null;
        SearchNode? bestWalk = null;
#if OFFLINE_SEARCH_EXPERIMENTS
        IlsTemperature? temperature = options.Anneal ? new(options.StallLimit) : null;
#endif
        int acceptedUphill = 0, acceptedPlateau = 0;
        SearchNode bestPartial = fallback;
        int maxTurn = _startTurnNumber, attempts = 0, stalled = 0, accepted = 0;
        int survivalStallLimit = options.ExtendStallAfterDeath
            ? (int)Math.Min(5L * options.StallLimit, int.MaxValue) : options.StallLimit;
        bool sawDeath = false, sawSurvival = false, hasAlternative = roots.Length > 1;
        int survivalExtensions = 0;
        int? firstExtensionAttempt = null;
        long? firstWinMs = null;
        long? firstWinTransitions = null;
        int? firstWinLoss = null;
        bool hitTarget = false, interrupted = false;
        int omissionTrials = 8;
        SearchNode? lastPotionWin = null;
        bool smart = options.LossFirst && _potionPolicy == SolverPotionPolicy.Smart;
        var protectedWalks = new List<SearchNode>?[playableRoots.Length];
        var resourceVisits = new int[playableRoots.Length];
        int protectedVisits = 0, stepDownVisits = 0, crossTurnStepDownWins = 0, guidedVisits = 0;
        int protectedSetups = 0, suffixRepairs = 0;
        bool renewed = false;
        SearchNode? spendReference = null;
        int spendVisits = 0;
        SearchNode? guidedStart = null;
        var openingPrior = !_includeTurnSetup && _fixedPrefixActions.Count == 0 ? policy.ExternalPrior : null;
        int? optimalAtExpansion = null;
        bool policyOptimal = false;
        bool useJoint = options.Enabled(IlsFeatures.Joint) && !anneal;
        var polish = useJoint && options.LossFirst && VerificationRoute == null && !collectProof
            ? new IlsPolishTrack(policy.LocalLane?.LaneCount ?? 1) : null;
        var joint = new IlsJointTrack();
        var failures = useJoint && options.LossFirst && playableRoots.Length == 1 && !collectProof &&
            (options.Role != IlsRole.Primary || policy.LocalLane == null)
            ? new IlsFailureFrontier<List<SearchNode>>() : null;
        var macros = !anneal && options.Enabled(IlsFeatures.Opening)
            ? CreateOpeningMacros(playableRoots, options, clock) : null;
        // The main lane, exact domains and diagnostic paths always expand the full action set.
        bool auxiliary = usePrefixTree && !collectProof && _ilsProofRootCards == null && options.LossFirst
            && options.Role != IlsRole.Primary
            && !CombatValueGuidance.DisableForEvaluation && !policy.VerifyIncrementalSearch
            && policy.Diagnostics.PathObserver == null && root.SupportsLocalLanes && !root.CapturedBaseLibCardModifiers;
#if OFFLINE_SEARCH_EXPERIMENTS
        auxiliary &= turns == null;
#endif
        var prior = auxiliary ? PolicyExpansion.For(options) : null;
        var subroots = auxiliary && macros != null && options.ActionBudget == null &&
            (policy.LocalLane != null || options.TacticalPreference.HasValue) && _profile.SoftTimeBudgetMilliseconds >= 1000
            ? new SubRootRestart(this, playableRoots[0], options, clock, macros.Pool, policy) : null;
        var tactics = auxiliary && macros != null && options.ActionBudget == null &&
            options.RestartPrefix == null && _profile.SoftTimeBudgetMilliseconds >= 1000
            ? new TacticalWalk(this, options, clock) : null;
        _run.Policy = prior;
        BeginIlsTurnCache();
        try
        {
            if (options.RestartPrefix is { } receipt) CheckRestartPrefix(playableRoots, receipt);
            foreach (SearchNode seed in roots.Where(n => n.IsTerminal))
                Observe(seed);

            bool exactRoot = roots.Length == 1 && playableRoots.Length == 1 && CanCheckExactRoot(roots[0]);
            if (exactRoot && !ShouldStop() && roots[0].Snapshot.HasSimulator
                && TryGetFixedDamageFight(roots[0], out var fight)
                && FixedDamageAllocation.TrySolve(fight.Damage, fight.LeftHp, fight.RightHp,
                    ShouldStop, out int[]? targets) && !ShouldStop())
            {
                if (targets == null)
                {
                    var edges = ExpandExact(roots[0]);
                    if (edges is { } fatalEdges)
                    {
                        _exhaustiveNoVictory = fatalEdges.Complete && !ShouldStop()
                            && fatalEdges.Children.Any(c => c.Action?.Kind == PlanActionKind.EndTurn
                                && c.IsTerminal && c.Snapshot.PlayerDead && !c.HasPredictionRisk);
                        ReleaseDroppedSnapshots(fatalEdges.Children, []);
                    }
                }
                else FollowFixedTargets(roots[0], fight, targets, ExpandExact, ShouldStop);
                policy.Diagnostics.Info($"[CombatSolver/Test] EXACT_ALLOCATION outcome={(_exhaustiveNoVictory ? "loss" : firstWinMs.HasValue ? "witness" : "unknown")}");
            }
            if (tactics != null && !ShouldStop())
                tactics.Start(playableRoots[0], ShouldStop, AdmitTactical, FinishTactical, Observe);
            while (!ShouldStop() && playableRoots.Length != 0
                && (OpeningWarmupPending() || stalled < options.StallLimit || HasPendingTurnWork() || ContinueAfterDeath() || TryRestart()))
            {
                // The producer may discover lethal pressure after T1.
                if (subroots != null && !macros!.ProtectShortRollouts)
                {
                    subroots.Probe(attempts, restarts, ShouldStop, Observe);
                    if (ShouldStop()) break;
                }
                // Even on a tight clock the first dry witness can afford a single
                // local cut. Leave root restarts and paid suffixes behind the gate.
                if (tactics != null && (_zeroPotionWin ??
                    (macros!.ProtectShortRollouts || macros.Pool.Pressure ? null : _lossFirstBest)) is { } referenceWin)
                {
                    tactics.Refine(referenceWin, ShouldStop, AdmitTactical, FinishTactical, Observe);
                    if (ShouldStop()) break;
                    // A paid win can be the only witness on a tight clock. Reprice
                    // a shifted purchase from its own prefix instead of waiting
                    // for the first dry line, which might never be found.
                    if (smart && root.SearchablePotionCount > 0 && !macros!.ProtectShortRollouts &&
                        !macros.Pool.Pressure && (_zeroPotionWin ?? _lossFirstBest) is { } witness)
                        tactics.Trade(witness, ShouldStop, AdmitTactical, FinishTactical, Observe);
                    if (ShouldStop()) break;
                }
                // Audit each improved incumbent once, outside Observe so replay cannot
                // recursively audit a sibling or hold the previous batch's simulators.
                if (polish != null && _lossFirstBest is { } incumbent && polish.NeedsReview(incumbent))
                {
                    polish.Review(this, incumbent, ShouldStop, n =>
                    {
                        if (beforeParent(n, 1, completed.Count)) return true;
                        interrupted = true;
                        return false;
                    }, n => afterParent(n, 1, completed.Count), Observe);
                    if (ShouldStop()) break;
                }
                List<SearchNode>? turnPath = null;
#if OFFLINE_SEARCH_EXPERIMENTS
                if (turns != null)
                {
                    long before = _simulatedActionWork!.Total;
                    // Keep the ordinary repair styles as a warm start. Award subsequent
                    // DFS work from measured action cost, including rehydration of prefixes.
                    bool smallProof = tree?.CollectProof == true;
                    bool widen = exhausted || stalled >= options.StallLimit;
                    long credit = turns.RepairActions / (stalled >= 8 ? 1 : 2) - turns.DfsActions;
                    if (smallProof || widen || attempts >= 3 && credit > 0)
                    {
                        turns.Advance(smallProof ? 6 : 10,
                            () => ShouldStop() || !smallProof && !widen && _simulatedActionWork.Total - before >= credit,
                            key => (Children(key), completeTurnParents.Contains(key)), options.MaxActions);
                        turns.DfsActions += _simulatedActionWork.Total - before;
                    }
                    if (turns.OpeningComplete && _lossFirstBest is { } win)
                    {
                        var found = LossWinCost(win);
                        if (WinCost.PolicyOptimal(found))
                            lossTargetReached = true;
                    }
                    if (ShouldStop()) break;
                    if (attempts % 3 == 2 || widen) turnPath = turns.TakeRepair();
                    if (exhausted && turnPath == null)
                    {
                        if (!turns.HasWork && !turns.HasRepairs) break;
                        continue;
                    }
                }
                long repairStart = _simulatedActionWork!.Total;
#endif
                int startAttempt = attempts - attemptsBeforeStart;
                int openingPass = fairOpeningVisits / playableRoots.Length;
                // After every opening has a full repair, alternate a guaranteed
                // round-robin visit with an extra repair of the strongest observed root.
                bool extraVisit = openingIncumbents != null && openingPass >= 2
                    && (startAttempt & 1) == 0 && leadingSlot >= 0;
                if (extraVisit)
                {
                    rootSlot = leadingSlot;
                    extraOpeningVisits![rootSlot]++;
                }
                else rootSlot = fairOpeningVisits++ % playableRoots.Length;
                // Each playable opening gets a protected seed and one perturbation per four visits.
                // All tracks debit the same parent/transition ledger. Restricted edges never enter the proof cache.
                int visit = resourceVisits[rootSlot]++;
                bool warmup = openingIncumbents != null && openingPass < 2;
                OpeningFamily? openingFamily = null;
                // The cycle specialist needs an uninterrupted first trajectory and
                // its repairs. Other setup lanes can produce macro openings immediately.
                bool protectCycle = _focusedSetup != null && options.Role == IlsRole.Rescue &&
                    !options.TacticalPreference.HasValue && _lossFirstBest == null && restarts == 0;
                if (!warmup && !protectCycle && macros != null && turnPath == null)
                {
                    turnPath = macros.Take(Children, ShouldStop,
                        auxiliary && options.TacticalPreference == null ? PressureChildren : null);
                    if (ShouldStop())
                    {
                        turnPath?[^1].Snapshot.ReleaseSimulator();
                        break;
                    }
                    if (turnPath != null)
                    {
                        openingFamily = macros.LastFamily;
                        if (useJoint) joint.ConsiderOpening(turnPath);
                        if (auxiliary) macros.Relay(turnPath[^1], Children, ShouldStop);
                    }
                }
                int protectionPeriod = options.Role == IlsRole.Conserve ? 2 : 4;
                if (turnPath == null && smart && !warmup && visit % protectionPeriod == (openingIncumbents == null ? 0 : 2 % protectionPeriod)
                    && (root.SearchablePotionCount > 0 || _lossFirstBest?.PotionCount > 0))
                {
                    protectedVisits++;
                    var saved = protectedWalks[rootSlot];
                    int resourceCut = saved is { Count: > 1 } ? ChooseIlsCut(saved, random, visit, options.Role) : 0;
                    var walk = ResourceWalk(saved == null ? playableRoots[rootSlot] : saved[resourceCut],
                        0, resourceCut > 0 ? saved!.GetRange(0, resourceCut) : [], saved != null, 2);
                    if (walk != null && (saved == null || CompareIlsPaths(walk[^1], saved[^1]) < 0))
                        protectedWalks[rootSlot] = walk;
                    attempts++;
                    continue;
                }
                if (turnPath == null && guidedStart != null && !warmup)
                {
                    guidedVisits++;
                    ResourceWalk(guidedStart, int.MaxValue, [], false, 2);
                    guidedStart = null;
                    if (ShouldStop()) break;
                }
                if (turnPath == null && smart && !warmup && visit % 4 == 3 && _lossFirstBest is { } repairWin
                    && VictoryValue(repairWin).OptionalPotions is > 0 and var potionCount
                    && OptionalPotionPrefix(repairWin, stepDownVisits) is { } repair)
                {
                    if (!ReferenceEquals(spendReference, repairWin))
                    {
                        spendReference = repairWin;
                        spendVisits = 0;
                    }
                    if (auxiliary && stepDownVisits % 2 == 0 && spendVisits < 6 * potionCount &&
                        TryRepairSpend(repairWin, suffixRepairs, potionCount, spendVisits >= 3 * potionCount))
                    {
                        spendVisits++;
                        suffixRepairs++;
                    }
                    else
                        ResourceWalk(repair, potionCount - 1, [], stepDownVisits > 0, stepDownVisits % 3, countCheaperWins: true);
                    stepDownVisits++;
                    attempts++;
                    continue;
                }
                bool probe = openingIncumbents != null && openingPass == 0;
                if (openingIncumbents != null) current = openingIncumbents[rootSlot];
                int localAttempt = openingIncumbents == null || extraVisit ? startAttempt : Math.Max(0, openingPass - 1);
                // A failed engine can break through a whole turn earlier than
                // the survival leader. Nominate it for a joint or single cut
                // without replacing the incumbent or its no-repeat schedule.
                // Keep one unperturbed survival track until a complete
                // rotation of repair styles has failed to improve it.
                List<SearchNode>? alternate = turnPath == null && localAttempt >= 3 &&
                    (options.Role != IlsRole.Rescue || stalled >= 9) &&
                    (localAttempt & 7) is 3 or 6 && _lossFirstBest == null && current is { Count: > 2 }
                    ? failures?.Alternate(current) : null;
                var reference = alternate ?? current;
                // Joint repairs and real next-turn openings use the ordinary suffix rollout,
                // terminal comparison and potion audit. A partial probe cannot evict a win.
                if (useJoint && turnPath == null && playableRoots.Length == 1 &&
                    joint.TryRepair(this, playableRoots[rootSlot], reference, _lossFirstBest, options,
                        localAttempt, Children, ShouldStop, out var proposal))
                {
                    if (proposal is not { Count: > 1 }) { stalled++; attempts++; continue; }
                    turnPath = proposal;
                }
                int style = openingFamily switch
                {
                    OpeningFamily.Engine or OpeningFamily.Cycle => 2,
                    OpeningFamily.Guard => 0,
                    _ when options.TacticalPreference == OpeningFamily.Tempo => localAttempt % 3 == 0 ? 0 : 1,
                    _ => options.Role switch
                    {
                        IlsRole.Rescue => localAttempt % 3 == 2 ? 1 : 0,
                        IlsRole.Conserve => 2,
                        IlsRole.Explore => (localAttempt + 1) % 3,
                        _ => localAttempt % 3
                    }
                };
                // A low-cost setup deserves a complete trial without spending the
                // remaining inventory. These restricted edges stay out of the proof tree.
                if (smart && turnPath is { Count: > 1 } && turnPath[^1].Turn > _startTurnNumber &&
                    (options.Role == IlsRole.Conserve ||
                        openingFamily is OpeningFamily.Engine or OpeningFamily.Cycle && options.Role == IlsRole.Explore))
                {
                    var start = turnPath[^1];
                    turnPath.RemoveAt(turnPath.Count - 1);
                    protectedSetups++;
                    turnPath = ResourceWalk(start, 0, turnPath, false, style);
                    if (auxiliary && policy.LocalLane == null && openingFamily.HasValue && options.TacticalSeed != null)
                        macros!.RelayImported(n => PressureChildren(n, false), ShouldStop);
                    if (turnPath == null || !turnPath[^1].IsTerminal)
                    {
                        attempts++;
                        stalled++;
                        continue;
                    }
                }
                // Open with three independent repairs; subsequent moves modify an incumbent.
                bool mutate = turnPath == null && (localAttempt >= 3 || earliestTurn.HasValue) && reference is { Count: > 1 };
                IlsMove? move = null;
                if (mutate && tree != null && alternate == null)
                {
                    schedule ??= new IlsMoveSchedule(current!, tree, interleave: useJoint,
                        protectNarrowCuts: options.Role == IlsRole.Rescue);
                    move = schedule.Next(random);
                    if (move == null && schedule.Covered)
                    {
                        exhausted = true;
                        if (!HasPendingTurnWork() && !TryRestart()) break;
                        continue;
                    }
                    if (move is { } scheduled) style = scheduled.Style;
                }
                int cut = move?.Cut ?? (mutate ? ChooseIlsCut(reference!, random, localAttempt, options.Role) : 0);
                // First give every playable root one expansion. Resume that exact
                // ordered prefix on its next visit, before starting other repair styles.
                List<SearchNode>? prefix = openingProbes != null && openingPass == 1 ? openingProbes[rootSlot] : null;
                var path = turnPath ?? prefix ?? (mutate ? reference!.GetRange(0, cut) : []);
                SearchNode anchor = turnPath != null || prefix != null ? path[^1] : mutate ? reference![cut] : playableRoots[rootSlot];
                if (turnPath == null && anchor.IsTerminal) { attempts++; stalled++; continue; }
                SearchNode node = anchor;
                if (turnPath == null && prefix == null) path.Add(node);
                bool reuseSuffix = mutate && style != 1 && options.Role != IlsRole.Explore;
                PlanAction? displaced = mutate ? reference![cut + 1].Action : null;
                try
                {
                    while (!node.IsTerminal && path.Count <= options.MaxActions
                        && node.Turn - _startTurnNumber < options.MaxTurns && !ShouldStop())
                    {
                        List<SearchNode>? children = Children(node);
                        if (children == null) break;
                        SearchNode? next = null;
                        try
                        {
                            if (children.Count == 0) break;
                            int step = path.Count - 1;
                            bool atCut = mutate && step == cut;
                            PlanAction? hint = reuseSuffix && step == cut + 1 ? displaced
                                : reuseSuffix && step + 1 < reference!.Count ? reference[step + 1].Action : null;
                            var recommendation = node.ActionCount == 0 ? openingPrior?.Match(children) : null;
                            if (recommendation != null && guidedVisits == 0 && guidedStart == null && !recommendation.IsTerminal)
                            {
                                guidedStart = recommendation;
                                policy.Diagnostics.Info($"[CombatSolver/Test] GUIDED_OPENING action={PolicyActionToken(recommendation.Action!)}");
                            }
                            next = atCut && move is { } forced ? forced.Alternative
                                : ChooseIlsChild(children, node, random, style, atCut, displaced, hint, style == 2,
                                    recommendation, options.Role);
                        }
                        finally
                        {
                            ReleaseDroppedSnapshots(children, next == null ? [] : [next]);
                        }
                        node.Snapshot.ReleaseSimulator();
                        node = next!;
                        path.Add(node);
                        if (probe) break;
                    }
                    if (!node.IsTerminal && path.Count > 1)
                        completed.Add(node); // Keep bounded, replayable partial plans if no rollout wins.
                    // Replace only after reaching a complete proposal or a deliberate horizon.
                    // A timeout halfway through a repair must not evict an accepted route.
                    if (probe && !node.IsTerminal)
                        openingProbes![rootSlot] = path;
                    else if (path.Count > 1 && (node.IsTerminal || !ShouldStop()))
                    {
                        RememberFailure(path);
                        SearchNode? previous = current?[^1];
                        bool improve = previous == null || CompareIlsPaths(node, previous) < 0;
                        bool replace = improve;
#if OFFLINE_SEARCH_EXPERIMENTS
                        if (!improve && temperature != null && previous != null && SameIlsTier(node, previous))
                        {
                            double delta = TrajectoryCost(node) - TrajectoryCost(previous);
                            replace = temperature.Accept(delta, _simulatedActionWork!.Total, random);
                            if (replace && delta > 0) acceptedUphill++;
                            if (replace && delta == 0) acceptedPlateau++;
                        }
#endif
                        if (replace)
                        {
                            current = path;
                            if (openingIncumbents != null) openingIncumbents[rootSlot] = path;
                            schedule = null; exhausted = false; accepted++;
                        }
                        ConsiderOpeningResult(node);
                        if (bestWalk == null || CompareIlsPaths(node, bestWalk) < 0)
                        {
                            bestWalk = node;
                            stalled = 0;
                        }
                        else stalled++;
                    }
                    else stalled++;
                }
                finally { node.Snapshot.ReleaseSimulator(); }
                if (omissionTrials > 0 && options.LossFirst && _lossFirstBest is { PotionCount: > 0 } potionWin &&
                    !ReferenceEquals(lastPotionWin, potionWin) && !ShouldStop())
                {
                    lastPotionWin = potionWin;
                    if (TryConserveSmartPotion(potionWin, ShouldStop, ref omissionTrials) is { } kept)
                    {
                        try { Observe(kept); }
                        finally { kept.Snapshot.ReleaseSimulator(); }
                    }
                }
#if OFFLINE_SEARCH_EXPERIMENTS
                if (turns != null)
                {
                    turns.RepairActions += _simulatedActionWork!.Total - repairStart;
                    if (options.TurnFeedback && _lossFirstBest != null
                        && (current == null || CompareIlsPaths(_lossFirstBest, current[^1]) < 0)
                        && turns.Path(_lossFirstBest) is { } winningPath)
                    {
                        current = winningPath;
                        schedule = null;
                        exhausted = false;
                        stalled = 0;
                    }
                }
#endif
                attempts++;
                if (attempts == 1 && exactRoot && !firstWinMs.HasValue && !ShouldStop()
                    && root.CapturedCardCount <= 8)
                {
                    SearchNode live = RefreshReleasedFallback(roots[0]);
                    try
                    {
                        bool loss = ProveSmallDefeat(live, ExpandExact, ShouldStop);
                        if (loss && !ShouldStop()) _exhaustiveNoVictory = true;
                    }
                    finally { live.Snapshot.ReleaseSimulator(); }
                    if (_exhaustiveNoVictory)
                        policy.Diagnostics.Info("[CombatSolver/Test] EXACT_EXHAUSTED outcome=loss");
                }
                if (tree?.CollectProof == true && bestWitness != null && !ShouldStop()
                    && tree.HasCompleteExpansion(roots[0]) && proofAttempts < 3
                    && (!ReferenceEquals(bestWitness, lastProbeWitness) || tree.Count >= 2 * lastProbeSize))
                {
#if OFFLINE_SEARCH_EXPERIMENTS
                    long proofStart = _simulatedActionWork!.Total;
#endif
                    proofAttempts++;
                    if (earliestTurn == null && TryCertifyIlsLossTurn(roots[0], bestWitness, tree, ExpandForProof,
                        out int minLoss, out int minTurn, out var tiedWinners))
                    {
                        (lossFloor, earliestTurn) = (minLoss, minTurn);
                        if (options.StopAtLossTurnFloor || options.LossFirst)
                        {
                            completed.Clear();
                            completed.AddRange(tiedWinners);
                            lossTargetReached = true;
                        }
                        else if (bestWitness != null && (bestWalk == null || CompareIlsPaths(bestWitness, bestWalk) < 0))
                        {
                            // The proof may discover a better concrete path than the seed rollout.
                            current = tree.ProofPath(bestWitness);
                            bestWalk = bestWitness;
                            schedule = null;
                            stalled = 0;
                        }
                    }
                    if (!options.LossFirst && !lossTargetReached && bestWitness != null)
                    {
                        certified = TryCertifyIlsVictory(roots[0], bestWitness, tree, ExpandForProof, out var strategicLoss);
                        lossFloor ??= strategicLoss;
                    }
#if OFFLINE_SEARCH_EXPERIMENTS
                    if (turns != null) turns.ProofActions += _simulatedActionWork!.Total - proofStart;
#endif
                    lastProbeWitness = bestWitness;
                    lastProbeSize = tree.Count;
                }
#if OFFLINE_SEARCH_EXPERIMENTS
                if (attempts == 3) temperature?.FinishCalibration(_simulatedActionWork!.Total, attempts);
#endif
                if (completed.Count > _profile.BeamWidth * 8 + 16)
                {
                    List<SearchNode> keep = Retention.RankFinal(completed);
                    completed.Clear();
                    completed.AddRange(keep);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ReportRun("cancelled");
            throw;
        }
        finally
        {
            _run.Policy = null;
            EndIlsTurnCache();
            foreach (SearchNode seed in roots) seed.Snapshot.ReleaseSimulator();
        }
        if (openingExpansions != null)
            policy.Diagnostics.Info($"[CombatSolver/Test] ILS_OPENINGS count={playableRoots.Length} expanded_by_root={string.Join(",", openingExpansions)} extra_visits_by_root={string.Join(",", extraOpeningVisits!)} leading_root={leadingSlot} leading_won={leadingOpeningResult != null && IsSimulatedVictory(leadingOpeningResult)}");
        targetReached = hitTarget;
        turnLayers = maxTurn - _startTurnNumber;
        fallback = bestPartial;
        if (lossTargetReached && options.LossFirst && !_includeTurnSetup && _fixedPrefixActions.Count == 0
            && VerificationRoute == null && _lossFirstBest is { } provedWin)
        {
            var cost = LossWinCost(provedWin);
            if (WinCost.PolicyOptimal(cost) || cost.Resources is { OptionalPotions: 0, DeathSaves: 0 }
                && cost.Loss == lossFloor && cost.KillTurn == earliestTurn)
                _provedIlsOptimum = cost with { Loss = battleDamage.HpLostSoFar + cost.Loss,
                    Potions = battleDamage.PotionsUsedSoFar + cost.Potions };
        }
        bool timedOut = clock.ElapsedMilliseconds >= _profile.SoftTimeBudgetMilliseconds;
        _ilsActionBudgetReached = options.ActionBudget is { } cap && _simulatedActionWork!.Total >= cap;
        string stopReason = _exhaustiveNoVictory ? "proved_loss" : policyOptimal ? "policy_optimal_reached" : lossTargetReached ? "proven_fastest_floor" : certified ? "certified" : hitTarget ? "target"
            : interrupted ? "interrupted" : timedOut ? "time" : _ilsActionBudgetReached ? "action_budget"
            : _run.Expanded >= EffectiveIlsNodeLimit ? "nodes" : exhausted ? "neighborhood" : "stall";
        ReportRun(stopReason);
#if OFFLINE_SEARCH_EXPERIMENTS
        if (turns != null) policy.Diagnostics.Info($"[CombatSolver/Test] TURN_ILS {turns.Summary}");
#endif
        return timedOut || interrupted;

        void ReportRun(string stopReason)
        {
            string summary = $"{joint.Summary} protected_setups={protectedSetups} {macros?.Summary} {_run.TurnCache?.Summary ?? IlsTurnCacheSummary}{prior?.Summary} spend_repairs={suffixRepairs} {polish?.Summary} {failures?.Summary} {subroots?.Summary} {tactics?.Summary}";
            if (_focusedSetup is { } opening)
                summary += $" setup_focus={string.Join('+', opening.Choices.SelectMany(p => p.Cards).Select(c => c.CardId))} setup_first_win={firstWinTransitions}";
            if (_lossFirstBest is { } bestWin && policy.LocalLane != null)
            {
                var cost = LossWinCost(bestWin);
                summary += $" lane_loss={cost.Loss} lane_price={cost.Resources?.PotionPrice} lane_kill={cost.KillTurn}";
            }
            policy.LocalLane?.ReportStop(stopReason, attempts, restarts, accepted, summary);
            policy.Diagnostics.Info($"[CombatSolver/Test] ILS_RUN seed={options.Seed} attempts={attempts} " +
                $"zero_track={protectedVisits} step_down={stepDownVisits} step_down_cross_turn_wins={crossTurnStepDownWins} guided={guidedVisits} after_optimum={(optimalAtExpansion.HasValue ? _run.Expanded - optimalAtExpansion : null)} accepted={accepted} anneal={anneal} uphill={acceptedUphill} plateau={acceptedPlateau} first_win_ms={firstWinMs} first_win_transitions={firstWinTransitions} " +
                $"first_win_loss={firstWinLoss} cached_visits={cacheHits} cached_parents={tree?.Count ?? openingCache?.Count ?? 0} " +
                $"proof_attempts={proofAttempts} proof_expanded={certificateExpansions} loss_floor={lossFloor} earliest_floor_turn={earliestTurn} " +
                $"survival_extensions={survivalExtensions} first_extension_attempt={firstExtensionAttempt} base_stall={options.StallLimit} survival_stall={survivalStallLimit} " +
                $"survival_restarts={restarts} last_seed={activeSeed} stop={stopReason} {summary}");
        }

        bool AdmitTactical(SearchNode parent)
        {
            if (beforeParent(parent, 1, completed.Count)) return true;
            interrupted = true;
            return false;
        }

        void FinishTactical(SearchNode parent) => afterParent(parent, 1, completed.Count);

        // Restricted pressure probes never populate the proof/prefix table.
        // Generation, accounting, boundary checks and final ordering stay shared.
        List<SearchNode>? PressureChildren(SearchNode parent, bool optional)
        {
            if (ShouldStop()) return null;
            if (!beforeParent(parent, 1, completed.Count)) { interrupted = true; return null; }
            var batch = BuildTrajectoryChildren(parent, allowOptionalPotions: optional,
                prior: optional ? prior : null);
            try
            {
                foreach (var child in batch)
                    if (child.IsTerminal || child.Turn != parent.Turn) Observe(child);
                afterParent(parent, 1, completed.Count);
                return batch;
            }
            catch { ReleaseDroppedSnapshots(batch, []); throw; }
        }

        // One short probe, three repair styles and one perturbation per opening
        // before interpreting request-wide stagnation. Hard limits always take priority.
        bool OpeningWarmupPending() => openingIncumbents != null
            && fairOpeningVisits / playableRoots.Length < 5;

        void ConsiderOpeningResult(SearchNode node)
        {
            if (openingIncumbents == null || rootSlot < 0) return;
            if (leadingOpeningResult != null && CompareIlsPaths(node, leadingOpeningResult) >= 0) return;
            leadingOpeningResult = node;
            leadingSlot = rootSlot;
        }

        bool ContinueAfterDeath()
        {
            if (stalled >= survivalStallLimit || !sawDeath || sawSurvival) return false;
            firstExtensionAttempt ??= attempts;
            survivalExtensions++;
            return true;
        }

        void RememberFailure(List<SearchNode> path)
        {
            if (failures == null || _lossFirstBest != null || path.Count < 3 ||
                !ReferenceEquals(path[0], playableRoots[0])) return;
            var last = path[^1];
            var state = last.Snapshot;
            if (!state.PlayerDead || last.HasPredictionRisk || last.BoundaryReason != SearchBoundaryReason.None) return;
            // Measure engine maturity at the last decision. Death cleanup may
            // have removed every friendly power. Use no post-death simulator.
            var live = path[^2].Snapshot;
            int maturity = IlsDamageWindow.SetupValue(live) + live.DamageWindow.Pending + live.FutureResourceValue;
            failures.Offer(new(state.DeathTurn ?? last.Turn,
                Math.Max(0, state.EnemyHp - state.DamageWindow.Pending), maturity, last.PotionStrategicCost), path);
        }

        bool TryRestart()
        {
            if (!options.RestartAfterDeath || !hasAlternative || ShouldStop()) return false;
            // A paid or high-loss win may stall far before the deadline. Reuse
            // the existing seed reservation for one more auxiliary start, with
            // a fully widened action set. Never replace the incumbent on timeout.
            if (renewed || restarts >= policy.IlsSeedCount - 1 - (subroots?.Count ?? 0)) return false;
            renewed = restarts == 0 && auxiliary && _lossFirstBest is { } paid
                && IlsJointTrack.ExpensiveWin(playableRoots[0], paid, VictoryValue(paid));
            if (renewed) prior?.CompleteWidth();
            bool refiningWin = renewed || restarts > 0 && _lossFirstBest != null;
            if (!refiningWin && (!sawDeath || sawSurvival || firstWinMs.HasValue)) return false;

            // Add an odd Weyl increment on 31 bits. System.Random maps opposite
            // signed seeds to the same stream, so use the nonnegative seed space.
            int previousSeed = activeSeed;
            int baseSeed = options.Seed == int.MinValue ? int.MaxValue : Math.Abs(options.Seed);
            restarts++;
            activeSeed = SearchSeedSequence.Advance(baseSeed, restarts);
            policy.Diagnostics.Info($"[CombatSolver/Test] ILS_RESTART index={restarts} previous_seed={previousSeed} seed={activeSeed} " +
                $"phase={(refiningWin ? "refine_win" : "survival")} incumbent_loss={_lossFirstBest?.Snapshot.CumulativePlayerHpLost} reason={(exhausted ? "neighborhood" : "stall")} attempts={attempts - attemptsBeforeStart} expanded={_run.Expanded} elapsed_ms={clock.ElapsedMilliseconds}");
            random = new Random(activeSeed);
            // Each start gets an independent trajectory and perturbation schedule.
            // Keep all terminal witnesses, progress and request-level budget counters.
            if (openingIncumbents != null)
            {
                Array.Clear(openingIncumbents);
                Array.Clear(openingProbes!);
            }
            attemptsBeforeStart = attempts;
            joint.ResetReference();
            failures?.Reset();
            fairOpeningVisits = 0;
            stalled = 0;
            sawDeath = exhausted = false;
            hasAlternative = roots.Length > 1;
            current = null;
            bestWalk = null;
            schedule = null;
            bestWitness = lastProbeWitness = null;
            lastProbeSize = 0;
            tree = usePrefixTree ? new(collectProof, prefixEdges) : null;
            return true;
        }

        bool HasPendingTurnWork()
        {
#if OFFLINE_SEARCH_EXPERIMENTS
            return turns is { HasWork: true } || turns is { HasRepairs: true };
#else
            return false;
#endif
        }

        // A cheaper win is a new proposal, never a claim of exact equivalence
        // to the original bottle audit. Keep each valid suffix action, then
        // repair from the first changed decision with no more optional spending.
        bool TryRepairSpend(SearchNode winner, int pass, int count, bool bridge)
        {
            int skip = pass % count;
            for (var step = winner; step.Parent is { } prefix && step.Action is { } move; step = prefix)
            {
                if (move.Kind != PlanActionKind.UsePotion || OptionalUses(step) == OptionalUses(prefix) || skip-- > 0)
                    continue;
                var branch = RefreshReleasedFallback(prefix);
                try
                {
                    if (branch.StateKey != prefix.StateKey)
                        throw new InvalidOperationException("Potion repair changed the anchor state.");
                    var actions = winner.Actions;
                    for (int i = step.ActionCount; i < actions.Count; i++)
                    {
                        if (ShouldStop() || branch.IsTerminal) break;
                        var action = actions[i];
                        // After testing all repair styles, also try the legal
                        // subsequence without the card the bottle supplied or
                        // funded. Never bypass a failed choice or a turn change.
                        if (bridge && action.Turn == branch.Turn && action.Kind == PlanActionKind.PlayCard
                            && !EnumeratePlannedCardActions(new(branch, true), true, action).Any()) continue;
                        var next = ReplayOmissionStep(branch, action);
                        if (next == null) break;
                        branch.Snapshot.ReleaseSimulator();
                        branch = next;
                    }
                    if (!ShouldStop())
                    {
                        if (branch.IsTerminal) Observe(branch);
                        else ResourceWalk(branch, 0, [], false, pass / count % 3, countCheaperWins: true);
                    }
                }
                finally { branch.Snapshot.ReleaseSimulator(); }
                return true;
            }
            return false;
        }

        // Alternate the first optional use and the most expensive one. Reopen the
        // previous turn as well on alternate passes so an earlier play can change the suffix.
        SearchNode? OptionalPotionPrefix(SearchNode winner, int pass)
        {
            SearchNode? cut = null;
            int highest = -1;
            for (var step = winner; step.Parent is { } parent; step = parent)
            {
                if (step.Action?.Kind != PlanActionKind.UsePotion ||
                    OptionalUses(step) == OptionalUses(parent)) continue;
                int price = step.PotionStrategicCost - parent.PotionStrategicCost;
                if (pass % 2 == 0 || price >= highest)
                {
                    highest = price;
                    cut = parent;
                }
            }
            if (cut != null && pass % 4 >= 2)
            {
                int earliest = Math.Max(_startTurnNumber, cut.Turn - 1);
                while (cut.Parent is { } parent && parent.Turn >= earliest) cut = parent;
            }
            return cut;
        }

        int OptionalUses(SearchNode node) =>
            ExplicitPotionUseCount(node) - _potionStrategy.EvaluateForcedUses(node).ForcedUseCount;

        List<SearchNode>? ResourceWalk(SearchNode start, int optionalLimit, List<SearchNode> path,
            bool perturb, int style, bool countCheaperWins = false)
        {
            bool sawCrossTurnWin = false;
            var node = start;
            path.Add(start);
            int perturbTurn = start.Turn;
            while (!node.IsTerminal && node.ActionCount < options.MaxActions &&
                node.Turn - _startTurnNumber < options.MaxTurns && !ShouldStop())
            {
                var live = RefreshReleasedFallback(node);
                try
                {
                    if (live.StateKey != node.StateKey) throw new InvalidOperationException("Resource repair changed the anchor state.");
                    if (!beforeParent(live, 1, completed.Count)) { interrupted = true; break; }
                    var children = BuildIlsChildren(node, live, allowOptionalPotions: OptionalUses(live) < optionalLimit);
                    SearchNode? chosen = null;
                    try
                    {
                        if (useJoint) CardChoiceSupport.CaptureTacticalPriors(children, _player);
                        foreach (var child in children)
                        {
                            Observe(child);
                            if (countCheaperWins && !sawCrossTurnWin && child.Snapshot.CombatEndedTurn > start.Turn
                                && EligibleLossWin(child) && OptionalUses(child) <= optionalLimit)
                                sawCrossTurnWin = true;
                        }
                        afterParent(live, 1, completed.Count);
                        if (children.Count == 0 || ShouldStop()) break;
                        bool vary = perturb && live.Turn >= perturbTurn && live.Turn <= start.Turn + 1;
                        chosen = ChooseIlsChild(children, live, random, style, vary, null, null, true,
                            role: options.Role, resourceWalk: true);
                        if (vary) perturbTurn = live.Turn + 1;
                        path.Add(chosen);
                        node = chosen;
                    }
                    finally { ReleaseDroppedSnapshots(children, chosen == null ? [] : [chosen]); }
                }
                finally { live.Snapshot.ReleaseSimulator(); }
            }
            node.Snapshot.ReleaseSimulator();
            if (sawCrossTurnWin) crossTurnStepDownWins++;
            RememberFailure(path);
            return path.Count > 1 ? path : null;
        }

        bool ShouldStop()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _exhaustiveNoVictory || certified || lossTargetReached || hitTarget || interrupted || _run.Expanded >= EffectiveIlsNodeLimit
                || options.ActionBudget is { } actionCap && _simulatedActionWork!.Total >= actionCap
                || clock.ElapsedMilliseconds >= _profile.SoftTimeBudgetMilliseconds;
        }

        (List<SearchNode> Children, bool Complete)? ExpandExact(SearchNode node)
        {
            if (ShouldStop() || !beforeParent(node, 1, completed.Count)) return null;
            List<SearchNode> children = BuildTurnChildren(node, out bool complete);
            try
            {
                foreach (var child in children) Observe(child);
                afterParent(node, 1, completed.Count);
                return (children, complete);
            }
            catch { ReleaseDroppedSnapshots(children, []); throw; }
        }

        List<SearchNode>? Children(SearchNode key)
        {
            if (tree != null && tree.TryGetChildren(key, out var known)) { cacheHits++; return known; }
            if (openingCache != null && openingCache.TryGetChildren(key, out var saved))
            {
                if (!beforeParent(key, 1, completed.Count)) { interrupted = true; return null; }
                cacheHits++;
                foreach (SearchNode child in saved) Observe(child);
                afterParent(key, 1, completed.Count);
                return saved;
            }
            SearchNode live = RefreshReleasedFallback(key);
            try
            {
                if (live.StateKey != key.StateKey) throw new InvalidOperationException("ILS prefix replay changed the anchor state.");
                if (!beforeParent(live, 1, completed.Count)) { interrupted = true; return null; }
#if OFFLINE_SEARCH_EXPERIMENTS
                bool complete = false;
                List<SearchNode> children = turns == null ? BuildIlsChildren(key, live) : BuildTurnChildren(live, out complete);
                if (complete) completeTurnParents.Add(key);
#else
                List<SearchNode> children = BuildIlsChildren(key, live);
#endif
                try
                {
                    if (useJoint) CardChoiceSupport.CaptureTacticalPriors(children, _player);
                    if (options.RestartAfterDeath && !hasAlternative)
                        hasAlternative = children.Count(child => !child.IsTerminal) > 1;
                    if (prior is not { Partial: true })
                    {
                        tree?.Remember(this, key, live, children);
                        if (key.ActionCount < 4)
                            openingCache?.Remember(this, key, live, children);
                    }
                    foreach (SearchNode child in children)
                    {
#if OFFLINE_SEARCH_EXPERIMENTS
                        turns?.Link(key, child);
#endif
                        Observe(child);
                    }
                    afterParent(live, 1, completed.Count);
                    if (openingExpansions != null) openingExpansions[rootSlot]++;
                    return children;
                }
                catch { ReleaseDroppedSnapshots(children, []); throw; }
            }
            finally { live.Snapshot.ReleaseSimulator(); }
        }

        List<SearchNode>? ExpandForProof(SearchNode key)
        {
            // Bounded requests for evidence. A partial proof always resumes ordinary ILS.
            if (tree!.Full || certificateExpansions >= 18 || ShouldStop()) return null;
            certificateExpansions++;
            var children = Children(key);
            if (children != null) ReleaseDroppedSnapshots(children, []);
            return children;
        }

        void Observe(SearchNode child)
        {
            if (child.Turn == _startTurnNumber + 1 && child.Parent?.Turn == _startTurnNumber && !child.HasPredictionRisk)
                policy.LocalLane?.ObserveOpening(child.StateKey);
            maxTurn = Math.Max(maxTurn, child.Turn);
            if (child.Score > bestPartial.Score) bestPartial = child;
            if (child.IsTerminal || child.Turn > child.Parent?.Turn)
                observeBoundary(child);
            if (!child.IsTerminal) return;
            completed.Add(child);
            if (options.ExtendStallAfterDeath && !child.Snapshot.HasRisk)
            {
                // A cutoff, pending choice or unsupported continuation cannot establish death.
                if (child.BoundaryReason == SearchBoundaryReason.None)
                {
                    sawDeath |= child.Snapshot.PlayerDead;
                    sawSurvival |= !child.Snapshot.PlayerDead && child.Snapshot.AllEnemiesDead;
                }
                else if (child.BoundaryReason == SearchBoundaryReason.EventDefeat && !child.Snapshot.PlayerDead)
                    sawSurvival = true; // Losing the timed training-dummy challenge leaves the player alive.
            }
            if (options.LossFirst ? EligibleLossWin(child) : IsSimulatedVictory(child))
            {
                // Expansion can discover a winning sibling not taken by the rollout.
                ConsiderOpeningResult(child);
                if (options.LossFirst)
                {
                    var cost = LossWinCost(child);
#if OFFLINE_SEARCH_EXPERIMENTS
                    turns?.Win(child, cost);
#endif
                    if (_lossFirstBest == null || cost.CompareTo(LossWinCost(_lossFirstBest)) < 0)
                        _lossFirstBest = child;
                    if (cost.Resources is { OptionalPotions: 0 } &&
                        (_zeroPotionWin == null || cost.CompareTo(LossWinCost(_zeroPotionWin)) < 0))
                        _zeroPotionWin = child;
                    if (ReferenceEquals(_lossFirstBest, child) && WinCost.PolicyOptimal(cost))
                    {
                        optimalAtExpansion ??= _run.Expanded;
                        policyOptimal = lossTargetReached = true;
                    }
                }
                firstWinMs ??= clock.ElapsedMilliseconds;
                firstWinTransitions ??= _simulatedActionWork!.Total;
                firstWinLoss ??= child.Snapshot.CumulativePlayerHpLost;
                if (tree?.CollectProof == true && (bestWitness == null || CompareIlsPaths(child, bestWitness) < 0))
                    bestWitness = child;
            }
            if (!options.LossFirst) hitTarget |= hpTarget(child);
        }
    }

    private bool SameIlsTier(SearchNode left, SearchNode right)
        => IsSimulatedVictory(left) == IsSimulatedVictory(right)
            && left.Snapshot.PlayerDead == right.Snapshot.PlayerDead
            && left.HasPredictionRisk == right.HasPredictionRisk && left.BoundaryReason == right.BoundaryReason
            && left.Snapshot.ProjectedDeathSaveUseCount == right.Snapshot.ProjectedDeathSaveUseCount
            && left.PotionStrategicCost == right.PotionStrategicCost && left.PotionCount == right.PotionCount
            && left.Snapshot.OutstandingStolenResource == right.Snapshot.OutstandingStolenResource
            && left.Snapshot.ForfeitsEncounterGold == right.Snapshot.ForfeitsEncounterGold
            && (!_enforcePotionDirectives || _potionStrategy.EvaluateForcedUses(left.Actions, root.HasRenewablePotionShapedRock)
                == _potionStrategy.EvaluateForcedUses(right.Actions, root.HasRenewablePotionShapedRock));

    private int CompareIlsPaths(SearchNode left, SearchNode right)
    {
        if (policy.Ils?.LossFirst == true)
        {
            bool leftWon = EligibleLossWin(left), rightWon = EligibleLossWin(right);
            if (leftWon && rightWon) return LossWinCost(left).CompareTo(LossWinCost(right));
            if (leftWon != rightWon) return leftWon ? -1 : 1;
        }
        // Among incomplete trajectories, survival and damage progress guide repair.
        // The shared final selector handles all retained routes and potion baselines.
        if (!IsSimulatedVictory(left) && !IsSimulatedVictory(right))
        {
            int survival = left.Snapshot.PlayerDead.CompareTo(right.Snapshot.PlayerDead);
            if (survival != 0) return survival;
            if (left.Snapshot.PlayerDead && right.Snapshot.PlayerDead && SameIlsTier(left, right))
            {
                int later = (right.Snapshot.DeathTurn ?? right.Turn).CompareTo(left.Snapshot.DeathTurn ?? left.Turn);
                if (later != 0) return later;
            }
            int remaining = left.Snapshot.EnemyHp.CompareTo(right.Snapshot.EnemyHp);
            if (remaining != 0) return remaining;
        }
        if (IsSimulatedVictory(left) != IsSimulatedVictory(right)) return IsSimulatedVictory(left) ? -1 : 1;
        int rescues = left.Snapshot.ProjectedDeathSaveUseCount.CompareTo(right.Snapshot.ProjectedDeathSaveUseCount);
        if (rescues != 0) return rescues;
        int resources = left.PotionStrategicCost.CompareTo(right.PotionStrategicCost);
        if (resources != 0) return resources;
        return ComparePotionFreePolicyBaselines(left, right, root.InitialPlayerHp,
            root.InitialPlayerMaxHp, _strategicBossHpRelief, root.PostCombatRelicHeal, _theftPolicy);
    }
}
