using System.Diagnostics;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamTacticsAsync(CombatState state)
    {
        var owner = state.Players[0];
        var ally = state.Players[1];
        state.Enemies.Single().SetCurrentHpInternal(26);
        var root = TeamDecisionRoot.Capture(state);
        var oracle = TeamOpeningOracle(root, phaseLimit: 2, victoryOnly: true);
        var search = TeamPotionSearch.Search(root, 2048, TimeSpan.FromSeconds(5), default,
            null, 53, TeamSearchOptions.Default, oracle.Actions, 32);
        AssertTeamReplay(root.ForkForVerification(), search);
        if (!search.Won || TeamAdviceSearch.Compare(search, oracle) > 0 || search.PolicyRows != 0 || search.ActionsDeferred != 0 ||
            search.JointMutations == 0 || search.BoundaryRestarts == 0 || search.BoundaryTransitions is <= 0 or > 256 ||
            search.Transitions > 2048 || TeamDecisionRoot.Capture(state).Fingerprint != root.Fingerprint)
            throw new InvalidOperationException($"Tactical repair failed: {search}");
        _completedChecks.Add($"TeamTactics:policyRows={search.PolicyRows}:joint={search.JointMutations}:" +
            $"restarts={search.BoundaryRestarts}:restartWork={search.BoundaryTransitions}/{search.Transitions}:replayed");

        foreach (var seat in state.Players) await ClearPlayerPilesAsync(seat);
        await InjectCardAsync(state, owner, new() { CardId = "BLOODLETTING", Count = 8 });
        await InjectCardAsync(state, owner, new() { CardId = "BASH" });
        await InjectCardAsync(state, owner, new() { CardId = "DEFEND_IRONCLAD" });
        SetEnergy(owner, 3);
        var branch = TeamDecisionRoot.Capture(state).NativeRoot!;
        var projected = new float[CombatPolicyFeatures.StateWidth];
        var independent = new float[CombatPolicyFeatures.StateWidth];
        CombatPolicyFeatures.WriteState(branch.Simulator, owner, projected);
        CombatPolicyFeatures.WriteSeat(branch.Simulator, ally, projected);
        CombatPolicyFeatures.WriteState(branch.Simulator, ally, independent);
        if (!projected.SequenceEqual(independent)) throw new InvalidOperationException("Seat feature contamination.");
        var sampler = new TeamTacticalSampling(true, []);
        var widths = new int[3];
        for (int i = 0; i < widths.Length; i++)
        {
            sampler.Begin(i);
            var plays = branch.SampleActions(default, owner.NetId, new(17), sampler).ToArray();
            widths[i] = plays.Length;
            if (!plays.Any(p => p.Action.ItemId == "BASH") || !plays.Any(p => p.Action.ItemId == "DEFEND_IRONCLAD")
                || plays.Any(p => !float.IsFinite(sampler.Prior(p.Action))) ||
                plays.Select(p => p.Action.Slot).Distinct().Count() != plays.Length)
                throw new InvalidOperationException("Mandatory attack/block was deferred or a physical slot repeated.");
        }
        if (widths[0] >= widths[1] || widths[1] >= widths[2] || sampler.PolicyRows == 0 || sampler.ActionsDeferred == 0 ||
            widths[2] != branch.Successors(default, actorFilter: owner.NetId).Count())
            throw new InvalidOperationException($"Action widening failed: {string.Join('/', widths)}.");
        _completedChecks.Add($"TeamPolicy:visits={string.Join('/', widths)}:protected=attack/block:full=exact");

        foreach (var seat in state.Players) await ClearPlayerPilesAsync(seat);
        foreach (string id in new[] { "STRIKE_IRONCLAD", "DEFEND_IRONCLAD" })
            await InjectCardAsync(state, ally, new() { CardId = id, Count = 2 });
        InjectPotionForTest(owner, "FLEX_POTION");
        InjectPotionForTest(owner, "SPEED_POTION");
        void CheckWindow(int energy, bool free)
        {
            SetEnergy(ally, energy);
            var start = TeamDecisionRoot.Capture(state).NativeRoot!;
            var policy = new TeamRolloutPolicy();
            foreach (string id in new[] { "FLEX_POTION", "SPEED_POTION" })
            {
                var (action, result) = start.Successors(default, actorFilter: owner.NetId)
                    .Single(x => x.Action.ItemId == id && x.Action.TargetId == ally.Creature.CombatId);
                double score = policy.Score(start, result, [action], 0, 0, IlsRole.Rescue, out bool idle);
                int expected = 5 * (energy + (free && id == "FLEX_POTION" ? 1 : 0));
                if (score != expected || idle != (expected == 0))
                    throw new InvalidOperationException($"{id} target E={energy} free={free}: score={score}, idle={idle}.");
            }
        }
        CheckWindow(0, false);
        CheckWindow(1, false);
        CheckWindow(2, false);
        await InjectCardAsync(state, ally, new() { CardId = "ANGER" });
        CheckWindow(0, true);
        SetEnergy(ally, 3);
        var small = TeamDecisionRoot.Capture(state).NativeRoot!;
        var forced = small.AvailableBottles.Single(b => b.PotionId == "FLEX_POTION") with { Directive = SolverPotionDirective.Force };
        var direct = small.ForSearch(new() { PotionDirectives = [forced] }, null);
        var fast = new TeamTacticalSampling(true, [forced]);
        fast.Begin(0);
        foreach (var seat in state.Players)
        {
            var expected = direct.Successors(default, actorFilter: seat.NetId).Select(e => e.Action).ToArray();
            var edges = direct.SampleActions(default, seat.NetId, new(17), fast).ToArray();
            if (edges.Length != (seat == owner ? 4 : 5) || fast.PolicyRows != 0 || fast.ActionsDeferred != 0 ||
                !TeamPotionSearch.SameRoute(expected, edges.Select(e => e.Action).ToArray()) ||
                edges.Any(e => fast.Prior(e.Action) != 0) ||
                seat == owner && edges.Count(e => e.Branch.ExplicitlyUsed(forced)) != 2)
                throw new InvalidOperationException($"Small-batch order, forced targets or prior changed for seat {seat.NetId}.");
        }
        _completedChecks.Add("TeamPolicy:small=4/5:policyRows=0:nativeOrder:forcedTargets=2");
        await ClearPlayerPilesAsync(ally);
        await InjectCardAsync(state, ally, new() { CardId = "BASH" });
        await InjectPowerAsync(state, ally, new() { Target = "Player", PowerId = "WEAK_POWER", Amount = 1 });
        SetEnergy(ally, 2);
        var weak = TeamDecisionRoot.Capture(state).NativeRoot!;
        int AfterHit(TeamNativePotionBranch before) => before.Successors(default, actorFilter: ally.NetId)
            .Single(x => x.Action.ItemId == "BASH").Branch.EnemyHp;
        var flex = weak.Successors(default, actorFilter: owner.NetId)
            .Single(x => x.Action.ItemId == "FLEX_POTION" && x.Action.TargetId == ally.Creature.CombatId);
        double marginal = new TeamRolloutPolicy().Score(weak, flex.Branch, [flex.Action], 0, 0);
        if (marginal != AfterHit(weak) - AfterHit(flex.Branch))
            throw new InvalidOperationException($"Temporary strength rounded against an already buffed attack: {marginal}.");
        _completedChecks.Add($"TeamBuff:allyEnergy=0/1/2:strength=0/5/10:dexterity=0/5/10:freeAttack=5:weak={marginal}");

        foreach (var seat in state.Players) await ClearPlayerPilesAsync(seat);
        foreach (string id in new[] { "BASH", "DEFEND_IRONCLAD", "STRIKE_IRONCLAD", "ANGER" })
            await InjectCardAsync(state, ally, new() { CardId = id });
        await InjectCardAsync(state, ally, new() { CardId = "PREPARED", UpgradeLevels = 1 });
        foreach (string id in new[] { "DEADLY_POISON", "DEFEND_SILENT" })
            await InjectCardAsync(state, ally, new() { CardId = id, Pile = "Draw" });
        InjectPotionForTest(ally, "ASHWATER");
        SetEnergy(ally, 3);
        var hand = TeamDecisionRoot.Capture(state);
        var selection = hand.NativeRoot!.ForSearch(new(ChoiceWidth: 32, MaxHandChoices: 32), null);
        var exact = selection.Successors(default, actorFilter: ally.NetId).ToArray();
        foreach (string id in new[] { "PREPARED", "ASHWATER" })
        {
            var full = exact.Where(e => e.Action.ItemId == id && (e.Action.Kind == "Card" ||
                e.Action.TargetId == ally.Creature.CombatId)).ToArray();
            if (full.Length < 9) throw new InvalidOperationException($"Expected multiple {id} combinations.");
            var sizes = new int[3];
            for (int visit = 0; visit < sizes.Length; visit++)
            {
                sampler.Begin(visit);
                var sample = selection.SampleActions(default, ally.NetId, new(17), sampler)
                    .Where(e => e.Action.ItemId == id && (e.Action.Kind == "Card" || e.Action.TargetId == ally.Creature.CombatId))
                    .ToArray();
                sizes[visit] = sample.Length;
                if (sample.Length != (visit == 0 ? 4 : visit == 1 ? 8 : full.Length))
                    throw new InvalidOperationException($"{id} visit={visit} width={sample.Length}/{full.Length}.");
                foreach (var edge in sample)
                {
                    var replay = selection.Successors(default, edge.Action).Single();
                    var enemy = state.Enemies.Single();
                    foreach (var player in state.Players)
                        AssertSnapshotEqual(CaptureSimulated(edge.Branch.Simulator,
                            (SimulatedCombatState)edge.Branch.Simulator.State.CombatState, player, enemy, false),
                            CaptureSimulated(replay.Branch.Simulator, (SimulatedCombatState)replay.Branch.Simulator.State.CombatState,
                                player, enemy, false), id, $"seat{player.NetId}");
                }
            }
            _completedChecks.Add($"TeamSubset:{id}:{string.Join('/', sizes)}:replayed");
        }

        // Reuse the sampler on the same slots, now with only five legal actions.
        // No stale bias may survive, and Prepared still has 15 possible replies.
        var disabled = selection.AvailableBottles.Single(b => b.PotionId == "ASHWATER") with { Directive = SolverPotionDirective.Disabled };
        var narrow = hand.NativeRoot.ForSearch(new(ChoiceWidth: 32, MaxHandChoices: 32) { PotionDirectives = [disabled] }, null);
        int rows = sampler.PolicyRows, choices = sampler.ChoiceRows;
        sampler.Begin(0);
        var replies = narrow.SampleActions(default, ally.NetId, new(17), sampler).ToArray();
        if (sampler.PolicyRows != rows || sampler.ChoiceRows <= choices ||
            replies.Count(e => e.Action.ItemId == "PREPARED") != 4 ||
            replies.Any(e => e.Action.Kind != "Card" || sampler.Prior(e.Action) != 0))
            throw new InvalidOperationException("Small-batch filtering lost choice sampling or leaked an old action prior.");
        _completedChecks.Add("TeamPolicy:wideToSmall:disabledPotion:choiceWidth=4:zeroBias");
        await AssertModelFeaturesAsync(state);
    }

    private void AssertTeamChoiceWidening(TeamDecisionRoot root, ulong actor,
        Func<TeamAction, bool> accept, HashSet<string> expected)
    {
        var work = new TeamActionCache(0);
        var branch = root.NativeRoot!.ForSearch(new(ChoiceWidth: 32, MaxHandChoices: 32), work);
        var sampler = new TeamTacticalSampling(true, []);
        var random = new Random(17);
        var previous = new HashSet<string>();
        for (int visit = 0; visit < 3; visit++)
        {
            sampler.Begin(visit);
            var next = branch.SampleActions(default, actor, random, sampler).Where(x => accept(x.Action))
                .Select(x => JsonSerializer.Serialize(x.Action)).ToHashSet();
            if (next.Count != (visit == 0 ? 4 : visit == 1 ? 8 : expected.Count) ||
                !previous.IsSubsetOf(next) || !next.IsSubsetOf(expected))
                throw new InvalidOperationException($"Team selection widening failed at visit {visit}: {next.Count}.");
            previous = next;
        }
        if (sampler.ChoiceRows == 0 || sampler.ChoicesDeferred == 0)
            throw new InvalidOperationException("Choice prior was not evaluated before fork.");
        var capped = root.NativeRoot.ForSearch(new(ChoiceWidth: 3, MaxHandChoices: 32), null);
        var seen = new HashSet<string>();
        for (int visit = 0; visit <= 2 + expected.Count / 3; visit++)
        {
            sampler.Begin(visit);
            var sample = capped.SampleActions(default, actor, random, sampler).Where(x => accept(x.Action)).ToArray();
            if (sample.Length > 3) throw new InvalidOperationException("Exceeded the user's explicit width.");
            foreach (var candidate in sample) seen.Add(JsonSerializer.Serialize(candidate.Action));
        }
        if (!seen.SetEquals(expected)) throw new InvalidOperationException($"Narrow visits lost {expected.Count - seen.Count} replies.");

        // Interleave equal parent expansions and compare exact branch debits,
        // allocation and wall time without changing the live fixture.
        const int repeats = 12;
        var totals = new (long Bytes, long Ticks, long Forks)[2];
        for (int pass = -2; pass < repeats; pass++)
            for (int j = 0; j < 2; j++)
            {
                int mode = (j + pass) & 1;
                int forks = work.Forks;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                sampler.Begin(0);
                _ = branch.SampleActions(default, actor, random, mode == 0 ? null : sampler).Count();
                if (pass < 0) continue;
                totals[mode].Ticks += Stopwatch.GetTimestamp() - start;
                totals[mode].Bytes += GC.GetAllocatedBytesForCurrentThread() - bytes;
                totals[mode].Forks += work.Forks - forks;
            }
        if (totals[1].Forks >= totals[0].Forks || totals[1].Bytes >= totals[0].Bytes)
            throw new InvalidOperationException("Delayed choice expansion did not reduce allocation and forks.");
        string Describe(int mode) => $"forks={totals[mode].Forks / repeats}:bytes={totals[mode].Bytes / repeats}:" +
            $"ms={totals[mode].Ticks * 1000d / Stopwatch.Frequency / repeats:F3}";
        _completedChecks.Add($"TeamChoice:4/8/{expected.Count}:cap3={seen.Count}:full={Describe(0)}:first={Describe(1)}");
    }
}
