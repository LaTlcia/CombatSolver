using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    // OfflineSearchHarness SOLO-ILS-JOINT. A zero-energy root cannot play its
    // power until the potion has resolved. Re-expand and replay each block size.
    private async Task AssertIlsJointContractAsync(CombatState combat)
    {
        var frontier = new IlsFailureFrontier<object>();
        object survival = new(), tempo = new(), engine = new(), better = new();
        frontier.Offer(new(9, 71, 6, 0), survival);
        frontier.Offer(new(7, 9, 3, 0), tempo);
        frontier.Offer(new(8, 38, 35, 0), engine);
        frontier.Offer(new(6, 40, 30, 0), new());
        if (frontier.Alternate(survival) != tempo || frontier.Alternate(survival) != engine)
            throw new InvalidOperationException("A short, strong failed trajectory was lost.");
        frontier.Offer(new(9, 9, 35, 0), better);
        if (frontier.Alternate(better) != null)
            throw new InvalidOperationException("Dominated failure survived the new incumbent.");
        frontier.Reset();
        if (frontier.Alternate(engine) != null)
            throw new InvalidOperationException("Stale failure crossed a restart.");
        _completedChecks.Add("Joint:ParetoSurvivalResidualEngine:Domination:Reset");
        var order = new AdaptiveIlsSchedule.RepairOrder(79, true);
        var seen = new HashSet<(int, int)>();
        var random = new Random(13);
        for (int i = 0; i < 79 * 3; i++)
            if (order.Next(random) is not { } move || move.Style != i % 3
                || move.Alternative is < 0 or >= 79 || !seen.Add(move))
                throw new InvalidOperationException("Repair styles starved or repeated an edge.");
        if (order.Next(random) != null || AdaptiveIlsSchedule.JointSlot(9, false)
            || !AdaptiveIlsSchedule.JointSlot(9, true) || AdaptiveIlsSchedule.JointSlot(3, true))
            throw new InvalidOperationException("Incorrect early development reservation.");
        if (CardChoiceSupport.TopdeckPrior(15, true, true) <= CardChoiceSupport.TopdeckPrior(15, true, false)
            || CardChoiceSupport.TopdeckPrior(15, true, false) <= CardChoiceSupport.TopdeckPrior(15, false, false))
            throw new InvalidOperationException("Topdeck timing did not affect ordering.");

        var player = combat.Players.Single();
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        foreach (string id in new[] { "ANGER", "INFLAME", "DEFEND_IRONCLAD" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand" });
        InjectPotionForTest(player, "ENERGY_POTION");
        SetEnergy(player, 0);
        var root = CombatRootSnapshot.Capture(combat);
        var names = SolverDisplayNames.Capture(combat);
        var policy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), combat, false, null) with
        {
            PotionPolicy = SolverPotionPolicy.Smart,
            PotionStrategy = new(SolverPotionPolicy.Smart, []),
            VerifyIncrementalSearch = true,
        };
        var damage = BattleDamageTracker.Observe(combat);
        await Task.Run(() => new CombatBeamSolver(root, names, damage, policy, CancellationToken.None)
            .VerifyJointMovesForTesting());
        if (ContinuationStamp.CaptureLive(combat).StateText != root.ContinuationStamp.StateText)
            throw new InvalidOperationException("Joint repairs changed the captured combat.");
        await ClearOrderedEffectFixtureAsync(combat, player);
        await InjectCardAsync(combat, player, new() { CardId = "HEADBUTT", Pile = "Hand" });
        foreach (string id in new[] { "INFLAME", "DEFEND_IRONCLAD" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Discard" });
        await InjectRelicAsync(player, new() { RelicId = "CENTENNIAL_PUZZLE", AddWithoutObtainedEffects = true });
        SetEnergy(player, 1);
        var topRoot = CombatRootSnapshot.Capture(combat);
        var topNames = SolverDisplayNames.Capture(combat);
        await Task.Run(() => new CombatBeamSolver(topRoot, topNames, damage, policy, CancellationToken.None)
            .VerifyTopdeckPriorForTesting());
        _completedChecks.Add("Joint:2+3+4:EnergyToPower:Replay:Interleave:EarlyCuts:Topdeck");

        // A potion can end this player's turn by autoplaying a card. The
        // potion belongs to T, but its successor must be a playable T+1 node.
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        await InjectCardAsync(combat, player, new() { CardId = "VOID_FORM", Pile = "Draw" });
        InjectPotionForTest(player, "DISTILLED_CHAOS");
        var forcedRoot = CombatRootSnapshot.Capture(combat);
        var forcedNames = SolverDisplayNames.Capture(combat);
        var teacherRoot = TeamNativePotionBranch.Capture(combat);
        await Task.Run(() => new CombatBeamSolver(forcedRoot, forcedNames, damage, policy, CancellationToken.None)
            .VerifyForcedPotionBoundaryForTesting(teacherRoot));
        if (ContinuationStamp.CaptureLive(combat).StateText != forcedRoot.ContinuationStamp.StateText)
            throw new InvalidOperationException("Autoplay potion changed the live combat.");
        _completedChecks.Add("Joint:DistilledChaos:VoidForm:TurnAdvanced:DirectedReplay:FullReplay:SingleSeatFork");

        // A redundant bottle and an immediate pass offer a legal but slow
        // T2 kill. Neither of the first two extra attacks kills by itself.
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        InjectPotionForTest(player, "ENERGY_POTION");
        for (int i = 0; i < 3; i++)
            await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Hand" });
        await InjectCardAsync(combat, player, new() { CardId = "BLUDGEON", Pile = "Draw" });
        await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), 17);
        SetEnergy(player, 3);
        var polishRoot = CombatRootSnapshot.Capture(combat);
        var polishNames = SolverDisplayNames.Capture(combat);
        var polishPolicy = policy with { Ils = CombatSearchCoordinator.AdaptiveIls };
        await Task.Run(() => new CombatBeamSolver(polishRoot, polishNames, damage, polishPolicy, CancellationToken.None)
            .VerifyVictoryPolishForTesting());
        if (ContinuationStamp.CaptureLive(combat).StateText != polishRoot.ContinuationStamp.StateText)
            throw new InvalidOperationException("Victory polish changed the live combat.");
        _completedChecks.Add("Joint:InsertThree:OmitPotion:StrictReplay:WorkLimit");
    }
}

internal sealed partial class CombatBeamSolver
{
    internal SearchNode PolishVictoryForTesting(IReadOnlyList<PlanAction> actions, out string summary)
    {
        var node = CreateOpeningSearchSeed(Replay([]));
        try
        {
            foreach (var action in actions)
            {
                var next = ReplayOmissionStep(node, action)
                    ?? throw new InvalidOperationException($"Invalid polish input at #{node.ActionCount + 1} "
                        + $"T{action.Turn} {action.Kind} {action.CardId}{action.PotionId}.");
                node.Snapshot.ReleaseSimulator();
                node = next;
            }
            if (!EligibleLossWin(node)) throw new InvalidOperationException("Polish input must be a legal winning route.");
        }
        finally { node.Snapshot.ReleaseSimulator(); }
        return PolishVictoryForTesting(node, out summary);
    }

    internal SearchNode PolishVictoryForTesting(SearchNode win, out string summary)
    {
        var track = new IlsPolishTrack();
        var best = win;
        long start = _simulatedActionWork!.Total;
        track.Review(this, win, () => false, _ => true, _ => { }, candidate =>
        {
            if (LossWinCost(candidate).CompareTo(LossWinCost(best)) >= 0)
                throw new InvalidOperationException("Victory polish published a non-improvement.");
            best = candidate;
        });
        if (track.Transitions != _simulatedActionWork.Total - start || track.Transitions > IlsPolishTrack.Limit)
            throw new InvalidOperationException("Victory polish work accounting mismatch.");
        summary = track.Summary;
        return best;
    }

    internal void VerifyVictoryPolishForTesting()
    {
        var shared = new IlsPolishTrack(4);
        if (shared.Available(1_600, 50) != 200 || shared.Available(0, 50) != 106)
            throw new InvalidOperationException("First victory can starve the opening search.");
        shared.Transitions = 200;
        if (shared.Available(1_800, 50) != 0 || shared.Available(80_000, 50) != IlsPolishTrack.Limit / 4 - 200)
            throw new InvalidOperationException("Review work must not earn a new review allowance.");
        var original = CreateOpeningSearchSeed(Replay([]));
        try
        {
            Advance(PreparePotionActions(original).Single().Action);
            Advance(new(PlanActionKind.EndTurn, original.Turn));
            Advance(PrepareCardActions(original).First(a => a.Action.CardId == "BLUDGEON").Action);
            if (!EligibleLossWin(original) || original.PotionCount != 1)
                throw new InvalidOperationException("Missing test victory with a potion.");
        }
        finally { original.Snapshot.ReleaseSimulator(); }

        var exhausted = new IlsPolishTrack { Transitions = IlsPolishTrack.Limit - 1 };
        long start = _simulatedActionWork!.Total;
        exhausted.Review(this, original, () => false, _ => true, _ => { },
            _ => throw new InvalidOperationException("Spent an exhausted victory polish allowance."));
        if (_simulatedActionWork.Total - start > 1 || exhausted.Transitions > IlsPolishTrack.Limit)
            throw new InvalidOperationException("Victory polish exceeded the cross-restart work limit.");
        var result = PolishVictoryForTesting(original, out string summary);
        if (result.Actions.Count != 3 || result.Actions.Any(a => a.CardId != "STRIKE_IRONCLAD")
            || result.PotionCount != 0 || result.Snapshot.CombatEndedTurn != _startTurnNumber
            || result.Snapshot.HasSimulator)
            throw new InvalidOperationException($"Failed to insert three attacks and omit the bottle. {summary}");

        void Advance(PlanAction action)
        {
            var next = ReplayOmissionStep(original, action)
                ?? throw new InvalidOperationException($"Invalid victory polish fixture step: {action.Kind}.");
            original.Snapshot.ReleaseSimulator();
            original = next;
        }
    }

    internal void VerifyForcedPotionBoundaryForTesting(TeamNativePotionBranch teacherRoot)
    {
        var snapshot = Replay([]);
        SearchNode seed = new(null, 0, 0, 0, snapshot.Turn, SearchRouteTraits.None, 0, snapshot.Score,
            snapshot.StateKey, snapshot.HasRisk, snapshot.BoundaryReason, false, null, snapshot,
            CombatProgressState.Capture(snapshot));
        var children = BuildTrajectoryChildren(seed);
        try
        {
            var next = children.Single(c => c.Action?.PotionId == "DISTILLED_CHAOS");
            var action = next.Action!;
            if (next.IsTerminal || next.HasPredictionRisk || next.Snapshot.Turn != seed.Turn + 1
                || action.Turn != seed.Turn || !action.EndsPlayerTurn || next.Turn != next.Snapshot.Turn)
                throw new InvalidOperationException($"Forced potion boundary: action={action.Turn} ends={action.EndsPlayerTurn} " +
                    $"node={next.Turn} snapshot={next.Snapshot.Turn} terminal={next.IsTerminal} boundary={next.BoundaryReason}.");

            var full = Replay([action], validateSelections: true);
            try
            {
                AssertIncrementalEquivalent(action, [action], next.Snapshot, full);
                // The single-seat teacher gets a phase flag without a team
                // owner set. It must consume it before advancing and forking.
                var teacher = teacherRoot.Successors(default).Single(s => s.Action.ItemId == action.PotionId).Branch;
                var copy = teacher.ForkForProof();
                if (!teacher.LastActionAdvancedPhase || copy.RoundNumber != teacherRoot.RoundNumber + 1 ||
                    copy.WasReady(_player.NetId) || !copy.EndingPlayers().Contains(_player.NetId) ||
                    ContinuationStamp.CapturePredicted(_player, copy.Simulator, full.Turn).StateText !=
                        ContinuationStamp.CapturePredicted(_player, full.Simulator, full.Turn).StateText)
                    throw new InvalidOperationException("Single-seat automatic end did not match the solo continuation.");
                var direct = ReplayOmissionStep(seed, action)
                    ?? throw new InvalidOperationException("Directed replay rejected the forced potion turn.");
                try
                {
                    AssertIncrementalEquivalent(action, [action], direct.Snapshot, full);
                    if (direct.Turn != next.Turn || direct.Action?.EndsPlayerTurn != true
                        || ContinuationStamp.CapturePredicted(_player, direct.Snapshot.Simulator, direct.Turn).StateText
                            != ContinuationStamp.CapturePredicted(_player, full.Simulator, full.Turn).StateText)
                        throw new InvalidOperationException("Forced potion continuation mismatch.");
                }
                finally { direct.Snapshot.ReleaseSimulator(); }
            }
            finally { full.ReleaseSimulator(); }
        }
        finally { ReleaseDroppedSnapshots(children, []); snapshot.ReleaseSimulator(); }
    }

    internal void VerifyTopdeckPriorForTesting()
    {
        var snapshot = Replay([]);
        SearchNode seed = new(null, 0, 0, 0, snapshot.Turn, SearchRouteTraits.None, 0, snapshot.Score,
            snapshot.StateKey, snapshot.HasRisk, snapshot.BoundaryReason, false, null, snapshot,
            CombatProgressState.Capture(snapshot));
        var children = BuildTrajectoryChildren(seed);
        try
        {
            CardChoiceSupport.CaptureTacticalPriors(children, _player);
            var power = Top("INFLAME");
            var block = Top("DEFEND_IRONCLAD");
            float prior = power.TacticalChoicePrior;
            if (prior <= block.TacticalChoicePrior || block.TacticalChoicePrior <= 0
                || power.ProjectedPlayerHp < power.PlayerHp && prior < 10)
                throw new InvalidOperationException("Control of the next draw did not prioritize a power.");
            ReleaseDroppedSnapshots(children, []);
            CardChoiceSupport.CaptureTacticalPriors(children, _player);
            if (power.TacticalChoicePrior != prior)
                throw new InvalidOperationException("Released choice lost its topdeck prior.");
        }
        finally { ReleaseDroppedSnapshots(children, []); snapshot.ReleaseSimulator(); }

        SimulationSnapshot Top(string id) => children.Single(c => c.Action?.CardId == "HEADBUTT"
            && c.Action.Choice?.Cards.Single().CardId == id).Snapshot;
    }

    internal void VerifyJointMovesForTesting()
    {
        var snapshot = Replay([]);
        SearchNode seed = new(null, 0, 0, 0, snapshot.Turn, SearchRouteTraits.None, 0, snapshot.Score,
            snapshot.StateKey, snapshot.HasRisk, snapshot.BoundaryReason, false, null, snapshot,
            CombatProgressState.Capture(snapshot));
        var track = new IlsJointTrack();
        var first = BuildTrajectoryChildren(seed);
        var attack = first.Single(c => c.Action?.CardId == "ANGER");
        var after = BuildTrajectoryChildren(attack);
        var pass = after.First(c => c.Action?.Kind == PlanActionKind.EndTurn);
        ReleaseDroppedSnapshots(first, []);
        ReleaseDroppedSnapshots(after, []);
        List<SearchNode> route = [seed, attack, pass];
        try
        {
            for (int length = 2; length <= 4; length++)
            {
                if (!track.TryRepair(this, seed, route, null, new IlsOptions(13, MaxActions: length),
                        5, Expand, () => false, out var path) || path == null)
                    throw new InvalidOperationException("Missing potion-linked repair.");
                try
                {
                    if (path.Count != length + 1 || path[1].Action?.PotionId != "ENERGY_POTION"
                        || path[2].Action?.CardId != "INFLAME" || path.Any(n => n.Turn != seed.Turn))
                        throw new InvalidOperationException($"Wrong {length}-step potion-linked repair.");
                    var replay = Replay(path[^1].Actions);
                    try
                    {
                        if (replay.StateKey != path[^1].StateKey || replay.HasRisk)
                            throw new InvalidOperationException("Joint repair replay mismatch.");
                    }
                    finally { replay.ReleaseSimulator(); }
                }
                finally { path[^1].Snapshot.ReleaseSimulator(); }
            }
        }
        finally { snapshot.ReleaseSimulator(); }

        List<SearchNode> Expand(SearchNode key)
        {
            var live = RefreshReleasedFallback(key);
            try { return BuildTrajectoryChildren(live); }
            finally { live.Snapshot.ReleaseSimulator(); }
        }
    }
}
