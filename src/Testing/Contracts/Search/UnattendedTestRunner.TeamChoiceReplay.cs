using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamChoiceCacheAsync(CombatState state)
    {
        var owner = state.Players[0];
        var ally = state.Players[1];
        var enemy = state.Enemies.Single();
        foreach (var player in state.Players) await ClearPlayerPilesAsync(player);
        await InjectCardAsync(state, owner, new() { CardId = "DEFEND_IRONCLAD", Pile = "Hand" });
        foreach (var id in new[] { "STRIKE_IRONCLAD", "BASH", "STRIKE_IRONCLAD", "DEFEND_IRONCLAD", "ANGER", "HEADBUTT" })
            await InjectCardAsync(state, ally, new() { CardId = id, Pile = "Hand" });
        await InjectCardAsync(state, ally, new() { CardId = "BASH", Pile = "Draw", Count = 7 });
        var potion = InjectPotionForTest(owner, "GAMBLERS_BREW");
        int slot = owner.GetPotionSlotIndex(potion);
        var root = TeamDecisionRoot.Capture(state);
        var narrowOptions = new TeamSearchOptions(ChoiceWidth: 1, MaxHandChoices: 1);
        var wide = root.NativeRoot!.ForSearch(new(ChoiceWidth: 32, MaxHandChoices: 32), null);
        var narrow = root.NativeRoot.ForSearch(narrowOptions, null);
        var enabled = new TeamActionCache(8);
        var disabled = new TeamActionCache(0);
        var cached = root.NativeRoot.ForSearch(narrowOptions, enabled);
        var uncached = root.NativeRoot.ForSearch(narrowOptions, disabled);
        bool AllyPotion(TeamAction action) => action.Kind == "Potion" && action.Slot == slot &&
            action.TargetId == ally.Creature.CombatId;
        static string Key(TeamAction action) => System.Text.Json.JsonSerializer.Serialize(action);
        MoveStateSnapshot[] Snapshots(TeamNativePotionBranch branch) => state.Players.Select(p =>
            CaptureSimulated(branch.Simulator, (SimulatedCombatState)branch.Simulator.State.CombatState,
                p, enemy, includeSoloContinuation: false)).ToArray();
        var small = narrow.Successors(default, actorFilter: owner.NetId).Where(s => AllyPotion(s.Action)).ToArray();
        var large = wide.Successors(default, actorFilter: owner.NetId).Where(s => AllyPotion(s.Action)).ToArray();
        if (small.Length != 1 || large.Length <= small.Length || !narrow.HasUnresolvedSuccessors)
            throw new InvalidOperationException($"Expected genuinely selective coverage: narrow={small.Length}, wide={large.Length}.");
        AssertTeamChoiceWidening(root, owner.NetId, AllyPotion, large.Select(s => Key(s.Action)).ToHashSet());
        var outside = large.First(edge => edge.Action.Choices?.Length == 2 &&
            !small.Any(e => Key(e.Action) == Key(edge.Action)));
        var direct = narrow.Successors(default, outside.Action).Single();
        var predicted = Snapshots(direct.Branch);
        var original = Snapshots(outside.Branch);
        for (int i = 0; i < predicted.Length; i++)
            AssertSnapshotEqual(original[i], predicted[i], "TeamWideToNarrow", $"seat{i}");
        var selected = outside.Action.Choices!;
        var malformed = new[] {
            new[] { selected[0], selected[0] },
            new[] { selected[0] + "x", selected[1] },
            selected.Select(s => s.Replace($"@{ally.NetId}:", $"@{owner.NetId}:", StringComparison.Ordinal)).ToArray()
        };
        foreach (var bad in malformed)
            if (narrow.Successors(default, outside.Action with { Choices = bad }).Any())
                throw new InvalidOperationException("Bad physical occurrence, state digest or choosing seat was accepted.");
        var skip = large.Single(s => s.Action.Choices is [var entry] && entry == $"@{ally.NetId}:skip#0");
        if (narrow.Successors(default, skip.Action).Count() != 1)
            throw new InvalidOperationException("Optional empty group did not round-trip.");

        TeamNativePotionBranch? previous = null;
        foreach (int seed in new[] { 17, 81, 17 })
        {
            var a = new Random(seed);
            var b = new Random(seed);
            _ = cached.SampleEndRound(default, a);
            _ = uncached.SampleEndRound(default, b);
            var left = cached.SampleActions(default, owner.NetId, a).ToArray();
            var right = uncached.SampleActions(default, owner.NetId, b).ToArray();
            if (!left.Select(s => Key(s.Action)).SequenceEqual(right.Select(s => Key(s.Action))) || a.Next() != b.Next())
                throw new InvalidOperationException("Cache changed action ordering or sampled search RNG.");
            var defend = left.Single(e => e.Action.ItemId == "DEFEND_IRONCLAD").Branch;
            if (ReferenceEquals(defend, previous) || defend.HasUnresolvedSuccessors)
                throw new InvalidOperationException("Cached branches shared mutable coverage metadata.");
            for (int j = 0; j < left.Length; j++)
            {
                var expected = Snapshots(right[j].Branch);
                var actual = Snapshots(left[j].Branch);
                for (int i = 0; i < expected.Length; i++)
                    AssertSnapshotEqual(expected[i], actual[i], "TeamActionCache", $"edge{j}/seat{i}");
            }
            _ = defend.Successors(default, actorFilter: owner.NetId).ToArray();
            _ = right.Single(e => e.Action.ItemId == "DEFEND_IRONCLAD").Branch
                .Successors(default, actorFilter: owner.NetId).ToArray();
            previous = defend;
        }
        if (enabled.Hits != 2 || enabled.Forks + enabled.Hits != disabled.Forks ||
            enabled.PeakEntries != 1 || disabled.Hits != 0)
            throw new InvalidOperationException($"Invalid cache counts: {enabled.Hits}/{enabled.Forks}/{disabled.Forks}/{enabled.PeakEntries}.");
        try
        {
            _ = cached.SampleActions(new CancellationToken(true), owner.NetId, new(17)).ToArray();
            throw new InvalidOperationException("Cached parent ignored cancellation.");
        }
        catch (OperationCanceledException) { }
        if (TeamDecisionRoot.Capture(state).Fingerprint != root.Fingerprint)
            throw new InvalidOperationException("Search changed the live team root.");

        var ends = direct.Branch.EndingPlayers().Select(id => new TeamAction(id, "End", "", null));
        TeamAction[] route = [outside.Action, .. ends];
        var plans = new TeamChoiceTokens(root.Fingerprint);
        if (narrow.Limits != TeamBoundaryKind.ChoiceSamplingLimited ||
            !TeamPotionSearch.TryReplayDetailed(root, route, out _, out _, out _, plans: plans) ||
            plans.Read(root, route, 0) is not { Count: 1 } prepared || prepared[0].Chooser != ally.NetId)
            throw new InvalidOperationException("Narrow exploration lost the verified physical selection.");
        AssertTeamPendingReceipt(root, route, ally.NetId, direct.Branch);
        var lethal = root.ForkForVerification();
        lethal.NativeRoot!.Simulator.State.GetCreature(enemy).CurrentHp = 1;
        var solution = TeamPotionSearch.Search(lethal, 100, TimeSpan.FromSeconds(5), default, null, 19, narrowOptions, null, 16);
        if (!solution.Won || solution.Exploration.ChoiceSamplingLimited == 0 ||
            solution.BoundaryKind != TeamBoundaryKind.None || solution.Boundary != null)
            throw new InvalidOperationException($"Unselected limits leaked into victory: {solution.Won}/{solution.Exploration}/{solution.Boundary}.");
        var selector = new PlannedCardSelector(prepared);
        using var selections = RunManager.Instance.CardSelectorStack.PushSelector(ally, selector);
        potion.EnqueueManualUse(ally.Creature);
        while (owner.GetPotionAtSlotIndex(slot) == potion) { EnsureWithinDeadline(); await NextFrameAsync(); }
        await RunManager.Instance.ActionExecutor.FinishedExecutingActions();
        if (!selector.IsConsumed)
            throw new InvalidOperationException("Native target did not consume the multi-card selection.");
        for (int i = 0; i < predicted.Length; i++)
            AssertSnapshotEqual(predicted[i], CaptureActual(state, state.Players[i], enemy, false), "TeamChoiceDirectNative", $"seat{i}");
        _completedChecks.Add($"TeamChoiceCache:narrow={small.Length}:wide={large.Length}:hits={enabled.Hits}:native=2:wrongSeat/duplicate/digestRejected");
    }
}
