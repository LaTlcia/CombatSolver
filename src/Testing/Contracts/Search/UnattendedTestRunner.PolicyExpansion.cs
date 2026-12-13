using System.Diagnostics;
using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    // OfflineSearchHarness SOLO-POLICY-WIDENING. The deck is deliberately
    // broader than the first two quotas. All options must return on revisits.
    private async Task AssertPolicyExpansionAsync(CombatState combat)
    {
        var player = combat.Players.Single();
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        foreach (var id in new[] { "HEADBUTT", "INFLAME", "DEFEND_IRONCLAD", "BLOODLETTING",
            "EXPERTISE", "BATTLE_TRANCE", "DOUBLE_ENERGY", "OFFERING", "QUASAR", "RAGE" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand" });
        foreach (var id in new[] { "INFLAME", "DEFEND_IRONCLAD" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Discard" });
        InjectPotionForTest(player, "ENERGY_POTION");
        InjectPotionForTest(player, "FLEX_POTION");
        SetEnergy(player, 4);
        SetStars(player, 4);
        var root = CombatRootSnapshot.Capture(combat);
        AssertProjectedShuffleEquivalence(root.ForkSimulator(), player);
        _completedChecks.Add("ProjectedShuffle:Order:Rng:RootIsolation");
        var names = SolverDisplayNames.Capture(combat);
        var policy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), combat, false, null) with
        {
            PotionPolicy = SolverPotionPolicy.Smart,
            PotionStrategy = new(SolverPotionPolicy.Smart, []),
        };
        var damage = BattleDamageTracker.Observe(combat);
        await Task.Run(() => new CombatBeamSolver(root, names, damage, policy, CancellationToken.None)
            .VerifyPolicyExpansionForTesting());
        if (ContinuationStamp.CaptureLive(combat) != root.ContinuationStamp)
            throw new InvalidOperationException("Policy probes changed the captured root.");
        foreach (var item in player.Potions.ToArray()) item.Discard();
        await PreparePotionContinuationCardsAsync(combat, player);
        foreach (var id in new[] { "STRIKE_SILENT", "DEADLY_POISON", "WOUND" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand" });
        foreach (var id in new[] { "ASHWATER", "GAMBLERS_BREW", "ATTACK_POTION" })
            InjectPotionForTest(player, id);
        SetEnergy(player, 0); // Isolate selection admission from the action quota.
        var potionRoot = CombatRootSnapshot.Capture(combat);
        var potionNames = SolverDisplayNames.Capture(combat);
        _completedChecks.Add(await Task.Run(() => new CombatBeamSolver(potionRoot, potionNames, damage, policy,
            CancellationToken.None).VerifyPotionSubsetsForTesting()));
        if (ContinuationStamp.CaptureLive(combat) != potionRoot.ContinuationStamp)
            throw new InvalidOperationException("Potion selection probes changed the captured root.");
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), 1000);
        await PowerCmd.Apply<AccelerantPower>(new BlockingPlayerChoiceContext(), player.Creature, 1, player.Creature, null);
        foreach (var id in new[] { "PREPARED", "DEADLY_POISON", "PRECISE_CUT", "ASCENDERS_BANE", "BASH" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand",
                UpgradeLevels = id is "PREPARED" or "DEADLY_POISON" ? 1 : 0 });
        foreach (var id in new[] { "DEFEND_IRONCLAD", "STRIKE_IRONCLAD" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Draw" });
        InjectPotionForTest(player, "ENERGY_POTION");
        SetEnergy(player, 4);
        var smallRoot = CombatRootSnapshot.Capture(combat);
        var smallNames = SolverDisplayNames.Capture(combat);
        _completedChecks.Add(await Task.Run(() => new CombatBeamSolver(smallRoot, smallNames, damage, policy, CancellationToken.None)
            .VerifySmallPolicyBatchForTesting()));
        if (ContinuationStamp.CaptureLive(combat) != smallRoot.ContinuationStamp)
            throw new InvalidOperationException("Discard probes changed the captured root.");
        _completedChecks.Add("Policy:SmallBatch:ConditionalChoices:FamilySampling:ExploreDraws:DiscardScarcity:PoisonWindow:Doom:Thorns");
        await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Hand", UpgradeLevels = 1 });
        var choiceRoot = CombatRootSnapshot.Capture(combat);
        _completedChecks.Add(VerifyChoiceNet(choiceRoot.ForkSimulator(), player));
        if (ContinuationStamp.CaptureLive(combat) != choiceRoot.ContinuationStamp)
            throw new InvalidOperationException("Choice model probes changed the captured root.");
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        foreach (var id in new[] { "PHOTON_CUT", "DEFEND_IRONCLAD", "INFLAME" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand" });
        await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), 1);
        SetEnergy(player, 4);
        SetStars(player, 4);
        var lethal = CombatRootSnapshot.Capture(combat);
        var lethalNames = SolverDisplayNames.Capture(combat);
        await Task.Run(() => new CombatBeamSolver(lethal, lethalNames, damage, policy, CancellationToken.None)
            .VerifyTerminalSelectionForTesting());
        _completedChecks.Add("Policy:RescueExploreWiden:ConserveFullPrior:Protected:Monotone:Complete:Reveals:NoPotion:Replay:TerminalHand");
    }

    private static string VerifyChoiceNet(CombatPredictionSimulator simulator, Player player)
    {
        const int width = CombatChoiceFeatures.Width, count = 65;
        var hand = simulator.State.GetPlayerCombatState(player).Hand.Cards;
        var spec = new CardChoiceSpec(PlanChoiceEffect.Discard, PileType.Hand, 1, 1, hand, hand, 0);
        string[] ids = ["DEADLY_POISON", "STRIKE_IRONCLAD", "ASCENDERS_BANE"];
        Span<float> rows = stackalloc float[width * count];
        Span<float> row = stackalloc float[width];
        Span<CombatChoiceFeatures.Option> options = stackalloc CombatChoiceFeatures.Option[hand.Count];
        var prompt = new CombatChoiceFeatures(simulator, player, spec, options, row);
        for (int i = 0; i < ids.Length; i++)
        {
            var choice = CardChoiceSupport.BuildRequestedChoice(spec, [ids[i]]);
            var expected = rows.Slice(i * width, width);
            float baseline = CombatChoiceFeatures.Write(simulator, player, spec, choice, expected);
            PredictedCard card = hand.Single(c => c.Preview.Id.Entry == choice.Cards[0].CardId);
            if (baseline != prompt.Read([card], out _, out _) || !row.SequenceEqual(expected))
                throw new InvalidOperationException("Choice teacher used a different prompt from the runtime.");
        }
        if (rows[18] <= 0 || rows[19] <= 0 || rows[24] >= 0 || rows[width + 14] <= 0 ||
            rows[width * 2 + 20] != 1 || rows[23] >= rows[width + 23] || rows[23] >= rows[width * 2 + 23])
            throw new InvalidOperationException("Missing scarcity, poison, direct attack, curse or discard-cost signal.");
        // Keep the other discarded card fixed. Losing the final poison source
        // must change the projected hand, never the pre-choice context.
        var pair = spec with { MinCount = 2, MaxCount = 2 };
        Span<float> drop = stackalloc float[width];
        Span<float> keep = stackalloc float[width];
        CombatChoiceFeatures.Write(simulator, player, pair, CardChoiceSupport.BuildRequestedChoice(pair, [ids[0], ids[2]]), drop);
        CombatChoiceFeatures.Write(simulator, player, pair, CardChoiceSupport.BuildRequestedChoice(pair, [ids[1], ids[2]]), keep);
        if (!drop[..12].SequenceEqual(keep[..12]) || drop[16] != .4f || keep[16] != .4f ||
            drop[29] >= keep[29] || drop[18] <= keep[18] || drop[20] != keep[20])
            throw new InvalidOperationException("Discard projections lost their common prompt or remaining poison source.");
        var top = spec with { Effect = PlanChoiceEffect.MoveToDrawTop };
        CombatChoiceFeatures.Write(simulator, player, top, CardChoiceSupport.BuildRequestedChoice(top, [ids[0]]), row);
        if (row[2] != 1 || row[25] <= 0)
            throw new InvalidOperationException("A topdeck before an available draw lost its immediate redraw value.");
        for (int i = ids.Length; i < count; i++)
        {
            var target = rows.Slice(i * width, width);
            rows.Slice(i % ids.Length * width, width).CopyTo(target);
            target[i % width] += i / 64f;
        }

        Span<float> scores = stackalloc float[count + 1];
        scores[^1] = 997f;
        var parameters = CombatChoiceNetwork.Parameters;
        if (parameters.Length != 3553) throw new InvalidOperationException("Unexpected choice network size.");
        CombatChoiceNetwork.ScoreBatch(rows, scores[..count]);
        float difference = 0;
        for (int i = 0; i < count; i++)
        {
            float scalar = CombatChoiceNetwork.Scalar(rows.Slice(i * width, width));
            difference = Math.Max(difference, Math.Abs(scalar - scores[i]));
        }
        if (scores[^1] != 997f || !float.IsFinite(difference) || difference > .0001f)
            throw new InvalidOperationException($"Choice SIMD mismatch {difference}, sentinel={scores[^1]}.");
        if (scores[0] >= Math.Min(scores[1], scores[2]))
            throw new InvalidOperationException($"Only affordable poison source ranked for discard: {scores[0]}, {scores[1]}, {scores[2]}.");
        const int repeats = 128;
        long start = Stopwatch.GetTimestamp(), bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < repeats; i++) CombatChoiceNetwork.ScoreBatch(rows, scores[..count]);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / (count * repeats);
        if (allocated != 0) throw new InvalidOperationException($"SIMD inference allocated {allocated} bytes.");
        return $"ChoiceNet:teacher=runtime:paired-discard:redraw:n={count}:maxAbs={difference:G3}:bytes={allocated}:ns={ns:F1}:" +
            $"discardPoison={scores[0]:F4}:strikePlus={scores[1]:F4}:curse={scores[2]:F4}";
    }
}

internal sealed partial class CombatBeamSolver
{
    internal string VerifyPotionSubsetsForTesting()
    {
        var seed = CreateOpeningSearchSeed(Replay([]));
        var reference = BuildTrajectoryChildren(seed);
        int rows = 0;
        float Inspect(ReadOnlySpan<float> row)
        {
            foreach (float x in row)
                if (!float.IsFinite(x)) throw new InvalidOperationException("Non-finite potion selection feature.");
            rows++;
            return CombatChoiceGuidance.Bias(row);
        }
        try
        {
            var all = reference.Where(n => n.Action!.Kind == PlanActionKind.UsePotion).ToArray();
            if (all.Select(n => n.Action!.PotionSlot).Distinct().Count() != 3 ||
                !all.Any(n => n.Action!.Choice is { Effect: PlanChoiceEffect.Exhaust } choice &&
                    choice.Cards.Count == 1 && choice.Cards[0].OptionOccurrence > 0))
                throw new InvalidOperationException("Missing full potion set or duplicate physical copy.");
            var prior = new PolicyExpansion(true) { ChoiceScore = Inspect };
            List<PlanAction> previous = [];
            int firstForks = 0, fullForks = 0, saved = 0;
            foreach (int width in new[] { 4, 8, int.MaxValue })
            {
                int before = _run.ForkCount, beforeRows = rows, routed = prior.RoutedScores;
                var batch = BuildTrajectoryChildren(seed, prior: prior);
                int forks = _run.ForkCount - before;
                try
                {
                    var actions = batch.Where(n => n.Action!.Kind == PlanActionKind.UsePotion).ToList();
                    if (prior.Partial != (width != int.MaxValue) || rows - beforeRows != all.Length ||
                        prior.RoutedScores - routed != actions.Count || previous.Any(move =>
                            !actions.Any(n => SameIlsMove(n.Action, move))))
                        throw new InvalidOperationException($"Potion width={width}, rows={rows - beforeRows}/{all.Length}, " +
                            $"routed={prior.RoutedScores - routed}/{actions.Count}, partial={prior.Partial}, {prior.Summary}.");
                    foreach (var group in all.GroupBy(n => n.Action!.PotionSlot))
                    {
                        int count = group.Count();
                        bool reveal = group.First().Action!.Choice!.Effect == PlanChoiceEffect.GenerateToHand;
                        var chosen = actions.Where(n => n.Action!.PotionSlot == group.Key).ToArray();
                        if (chosen.Length != (reveal ? count : Math.Min(count, width)) || !reveal && count <= 8 ||
                            !chosen.Any(n => n.Action!.Choice!.Cards.Count == 0) ||
                            !reveal && !chosen.Any(n => n.Action!.Choice!.Cards.Count > 0 &&
                                n.Action.Choice.Cards.All(c => c.CardId != "DEADLY_POISON")))
                            throw new InvalidOperationException($"Potion slot={group.Key} width={width} chosen={chosen.Length}/{count}.");
                    }
                    foreach (var child in actions)
                    {
                        var action = child.Action!;
                        if (!all.Any(n => SameIlsMove(n.Action, action)) || !float.IsFinite(child.Snapshot.ActionPrior))
                            throw new InvalidOperationException("Unknown potion subset or non-finite prior.");
                        if (previous.Any(move => SameIlsMove(action, move))) continue;
                        var replay = Replay([action], validateSelections: true);
                        try { AssertIncrementalEquivalent(action, [action], child.Snapshot, replay); }
                        finally { replay.ReleaseSimulator(); }
                    }
                    previous = actions.Select(n => n.Action!).ToList();
                    if (width == 4)
                    {
                        (firstForks, saved) = (forks, reference.Count - batch.Count);
                        var deferred = all.First(n => !previous.Any(move => SameIlsMove(n.Action, move)));
                        var directed = ReplayOmissionStep(seed, deferred.Action!)
                            ?? throw new InvalidOperationException("Deferred potion answer was lost during directed replay.");
                        try
                        {
                            if (directed.StateKey != deferred.StateKey || !SameIlsMove(directed.Action, deferred.Action))
                                throw new InvalidOperationException("Directed replay changed the deferred potion answer.");
                        }
                        finally { directed.Snapshot.ReleaseSimulator(); }
                    }
                    if (width == int.MaxValue)
                    {
                        fullForks = forks;
                        CheckFull(batch);
                    }
                }
                finally { ReleaseDroppedSnapshots(batch, []); }
            }
            if (saved <= 0 || fullForks - firstForks != saved)
                throw new InvalidOperationException($"Postponed {saved} choices, fork delta={fullForks - firstForks}.");
            var conserve = BuildTrajectoryChildren(seed, prior: new PolicyExpansion(false));
            try { CheckFull(conserve); }
            finally { ReleaseDroppedSnapshots(conserve, []); }
            return $"PotionSubsets:4/8/full:rows={rows}:forks={firstForks}/{fullForks}:strict:copies:reveal";
        }
        finally
        {
            ReleaseDroppedSnapshots(reference, []);
            seed.Snapshot.ReleaseSimulator();
        }

        void CheckFull(List<SearchNode> batch)
        {
            if (batch.Count != reference.Count || batch.Where((child, i) => child.StateKey != reference[i].StateKey
                || !SameIlsMove(child.Action, reference[i].Action)).Any())
                throw new InvalidOperationException("Full potion expansion changed the unsampled action order.");
        }
    }

    private void VerifyStratifiedSampling(List<SearchNode> children, SearchNode seed)
    {
        var random = new Random(91);
        int passed = 0, usedPotion = 0, prepared = 0, poison = 0;
        HashSet<PlanCardChoice> choices = [];
        for (int i = 0; i < 12_000; i++)
        {
            var selected = ChooseIlsChild(children, seed, random, 0, true, null, null, false).Action!;
            if (selected.Kind == PlanActionKind.EndTurn) passed++;
            if (selected.Kind == PlanActionKind.UsePotion) usedPotion++;
            if (selected.CardId == "DEADLY_POISON") poison++;
            if (selected.CardId == "PREPARED")
            {
                prepared++;
                choices.Add(selected.Choice!);
            }
        }
        if (Math.Abs(4000 - passed) > 300 || Math.Abs(4000 - usedPotion) > 300
            || Math.Abs(poison - prepared) > 160 || choices.Count != 15)
            throw new InvalidOperationException($"Bad hierarchical draws: pass={passed} potion={usedPotion} " +
                $"poison={poison} prepared={prepared} choices={choices.Count}.");

        var first = children.Single(c => c.Action!.CardId == "DEADLY_POISON");
        var variants = children.Where(n => n.Action!.CardId == "PREPARED").Append(first).ToList();
        Span<double> noise = stackalloc double[variants.Count];
        choices.Clear();
        int singleton = 0;
        for (int trial = 0; trial < 12_000; trial++)
        {
            RankExploration(variants, random, noise);
            int winner = 0;
            for (int i = 1; i < noise.Length; i++)
                if (noise[i] > noise[winner]) winner = i;
            if (winner == variants.Count - 1) singleton++;
            else choices.Add(variants[winner].Action!.Choice!);
        }
        if (Math.Abs(singleton - 6000) > 250 || choices.Count != 15)
            throw new InvalidOperationException($"Biased exploration: singleton={singleton}, choices={choices.Count}.");
        var second = BuildTrajectoryChildren(first);
        try
        {
            var next = second.First(n => n.Action!.Kind == PlanActionKind.EndTurn);
            var tree = new IlsPrefixTree(false);
            tree.Remember(this, seed, seed, children);
            tree.Remember(this, first, first, second);
            VerifyOrder(new IlsMoveSchedule([seed, first, next], tree, interleave: true));
            VerifyOrder(new IlsMoveSchedule([seed, first, next], tree, interleave: true, protectNarrowCuts: true));
        }
        finally { ReleaseDroppedSnapshots(second, []); }

        void VerifyOrder(IlsMoveSchedule schedule)
        {
            var next = second.First(n => n.Action!.Kind == PlanActionKind.EndTurn);
            var missing = Enumerable.Range(0, 3).Select(_ => new HashSet<SearchNode>(
                children.Where(c => !c.IsTerminal && !ReferenceEquals(c, first))
                    .Concat(second.Where(c => !c.IsTerminal && !ReferenceEquals(c, next))),
                ReferenceEqualityComparer.Instance)).ToArray();
            int turn = 0;
            while (schedule.Next(random) is { } move)
                if (move.Style != turn++ % 3 || !missing[move.Style].Remove(move.Alternative))
                    throw new InvalidOperationException("Duplicated or out-of-order action in the repair schedule.");
            if (missing.Any(set => set.Count != 0))
                throw new InvalidOperationException("An unvisited choice was lost after sampling its siblings.");
        }
    }

    internal string VerifySmallPolicyBatchForTesting()
    {
        var seed = CreateOpeningSearchSeed(Replay([]));
        var prior = new PolicyExpansion(false);
        var children = BuildTrajectoryChildren(seed, prior: prior);
        try
        {
            var sim = seed.Snapshot.Simulator;
            var cards = sim.State.GetPlayerCombatState(_player).Hand.Cards;
            var prepared = children.Where(n => n.Action!.CardId == "PREPARED").ToArray();
            var poison = children.Single(n => n.Action!.CardId == "DEADLY_POISON");
            if (prior.Partial || prepared.Length != 15 || children.Count != 20)
                throw new InvalidOperationException($"Small descriptors unexpectedly limited: {children.Count}/{prepared.Length}.");
            Span<float> state = stackalloc float[CombatPolicyNetwork.StateWidth];
            Span<float> hidden = stackalloc float[CombatPolicyNetwork.Hidden];
            Span<float> action = stackalloc float[CombatPolicyNetwork.ActionWidth];
            CombatPolicyFeatures.WriteState(sim, _player, state);
            CombatPolicyNetwork.Prepare(state, hidden);
            Span<float> value = stackalloc float[CombatValueFeatures.Width];
            CombatValueFeatures.Write(poison.Snapshot.Simulator, value);
            Span<float> next = stackalloc float[CombatPolicyFeatures.StateWidth];
            CombatPolicyFeatures.WriteState(poison.Snapshot.Simulator, _player, next);
            if (value[29] != CombatValueFeatures.Log(13, 20) || value[30] != CombatValueFeatures.Log(22, 20)
                || value[31] != CombatValueFeatures.Log(27, 20) || value[32] != 0
                || next[19] != value[27] || next[20] != value[28] || next[21] != value[31]
                || next[26] != value[36] || state[19] != 0 || state[20] == 0 || state[24] <= 0)
                throw new InvalidOperationException("Delayed damage, multiplier or cycle distance missing from policy parent.");
            CombatPolicyFeatures.WriteAction(sim, _player, null, null, null, 0, 0, null, action);
            var pass = children.Single(c => c.Action!.Kind == PlanActionKind.EndTurn);
            float passPrior = CombatPolicyGuidance.Bias(CombatPolicyNetwork.Score(hidden, action));
            if (action[2] >= 0 || action[4] >= 0 || passPrior == 0 || pass.Snapshot.ActionPrior != passPrior)
                throw new InvalidOperationException("EndTurn lost its energy, core-card or shared policy signal.");
            foreach (var item in EnumeratePlannedCardActions(new ExpansionPlan(seed, true)))
            {
                var target = item.Action.TargetIndex < 0 ? null : sim.State.Enemies[item.Action.TargetIndex];
                CombatPolicyFeatures.WriteAction(sim, _player, cards[item.HandIndex].Preview, null, target,
                    item.EnergyCost, item.StarCost, null, action);
                if (item.Action.CardId == "DEADLY_POISON" && (action[9] != 18f / 24 || action[10] != 9f / 24))
                    throw new InvalidOperationException("Action prior double-counted or lost additional poison ticks.");
                var expected = CombatPolicyGuidance.Bias(CombatPolicyNetwork.Score(hidden, action));
                var best = children.Where(c => c.Action!.CardId == item.Action.CardId).Max(c => c.Snapshot.ActionPrior);
                if (best == 0 || Math.Abs(best - expected) > 1e-5f)
                    throw new InvalidOperationException($"Descriptor prior drift on {item.Action.CardId}: {best} vs {expected}.");
            }
            VerifyStratifiedSampling(children, seed);
            double Loss(string id) => CardChoiceSupport.DiscardLoss(cards.Single(c => c.Preview.Id.Entry == id).Preview);
            var bestDiscardingCore = prepared.Where(n => n.Action!.Choice!.Cards.Any(c => c.CardId == "DEADLY_POISON"))
                .Max(n => n.Snapshot.TacticalChoicePrior);
            float bestDiscard = prepared.Max(n => n.Snapshot.TacticalChoicePrior);
            double dot = Loss("DEADLY_POISON"), cut = Loss("PRECISE_CUT"), curse = Loss("ASCENDERS_BANE");
            double rare = CardChoiceSupport.KeepValue(12, true, true, 3, false);
            double duplicate = CardChoiceSupport.KeepValue(12, false, true, 3, false);
            double shuffle = CardChoiceSupport.KeepValue(12, true, false, 0, true);
            if (dot <= curse || cut <= curse || bestDiscardingCore >= bestDiscard || rare <= duplicate || shuffle >= 0)
                throw new InvalidOperationException($"Discard ranking: dot={dot} cut={cut} curse={curse} " +
                    $"dropDot={bestDiscardingCore} best={bestDiscard} rare={rare} duplicate={duplicate} shuffle={shuffle}.");
            if (IlsDamageWindow.Poison(7, 1, 1) != 13 || IlsDamageWindow.Poison(3, 7, 1) != 6
                || IlsDamageWindow.Forecast(5, 7, 1, 0, 0, 2, 3, 0, 0, 0, 0, 3) != 5
                || IlsDamageWindow.Forecast(30, 7, 1, 0, 0, 0, 0, 0, 3, 0, 0, 3) != 9
                || IlsDamageWindow.Forecast(12, 2, 0, 0, 7, 2, 3, 3, 0, 0, 0, 1) != 12
                || IlsDamageWindow.Gain(seed.Snapshot, poison.Snapshot) != 27
                || IlsRepairScore(seed, poison, 0, false) <= 0)
                throw new InvalidOperationException($"Bad delayed projection: {poison.Snapshot.DamageWindow.Pending}.");
            var passed = ReplayOmissionStep(poison, new(PlanActionKind.EndTurn, poison.Turn))
                ?? throw new InvalidOperationException("Cannot resolve the poison boundary.");
            try
            {
                if (poison.Snapshot.EnemyHp - passed.Snapshot.EnemyHp != 13
                    || IlsDamageWindow.Gain(poison.Snapshot, passed.Snapshot) != 0)
                    throw new InvalidOperationException("A realized poison tick received a second reward on EndTurn.");
            }
            finally { passed.Snapshot.ReleaseSimulator(); }
            return VerifyDeferredForks(seed, children);
        }
        finally
        {
            ReleaseDroppedSnapshots(children, []);
            seed.Snapshot.ReleaseSimulator();
        }
    }

    private string VerifyDeferredForks(SearchNode seed, List<SearchNode> reference)
    {
        // Same frozen five-action root for both paths. Measure only expansion;
        // strict replay, assertions and snapshot disposal are outside the sample.
        int rows = 0;
        float Inspect(ReadOnlySpan<float> row)
        {
            if (row.Length != CardChoiceSupport.ChoiceFeatureCount || row[0] != 1 || row[16] != .4f)
                throw new InvalidOperationException("Choice feature shape or selected count changed.");
            foreach (float x in row)
                if (!float.IsFinite(x)) throw new InvalidOperationException("Non-finite selector input.");
            rows++;
            return CombatChoiceGuidance.Bias(row);
        }
        var prior = new PolicyExpansion(true) { ChoiceScore = Inspect };
        int firstForks = 0, fullForks = 0;
        long firstBytes = 0, fullBytes = 0;
        HashSet<StateFingerprint> previous = [];
        try
        {
            _run.Policy = prior;
            foreach (int width in new[] { 4, 8, 15 })
            {
                int oldForks = _run.ForkCount, captured = _run.CardChoicePrefixCaptures, reused = _run.CardChoicePrefixReuses;
                long before = GC.GetAllocatedBytesForCurrentThread();
                var batch = BuildIlsChildren(seed, seed);
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                int forks = _run.ForkCount - oldForks;
                try
                {
                    var actions = batch.Where(c => c.Action!.CardId == "PREPARED").ToArray();
                    if (prior.Partial != (width < 15) || actions.Length != width || batch.Count != width + 5
                        || _run.CardChoicePrefixCaptures - captured != 1 || _run.CardChoicePrefixReuses - reused != width)
                        throw new InvalidOperationException($"Expected one shared prefix + {width} branches, got " +
                            $"{_run.CardChoicePrefixCaptures - captured}/{_run.CardChoicePrefixReuses - reused}, " +
                            $"actions={actions.Length}, total={batch.Count}, {prior.Summary}.");
                    var current = actions.Select(n => n.StateKey).ToHashSet();
                    if (!previous.IsSubsetOf(current) || !current.IsSubsetOf(reference.Select(n => n.StateKey)))
                        throw new InvalidOperationException("Choice admission lost an earlier branch or invented a new one.");
                    foreach (var child in actions)
                    {
                        if (previous.Contains(child.StateKey)) continue;
                        var replay = Replay([child.Action!], validateSelections: true);
                        try { AssertIncrementalEquivalent(child.Action!, [child.Action!], child.Snapshot, replay); }
                        finally { replay.ReleaseSimulator(); }
                    }
                    previous = current;
                    if (width == 4)
                    {
                        if (actions.All(c => c.Action!.Choice!.Cards.Any(t => t.CardId == "DEADLY_POISON")))
                            throw new InvalidOperationException("Every admitted choice discarded the only damage engine.");
                        (firstForks, firstBytes) = (forks, bytes);
                    }
                    if (width == 15)
                    {
                        if (!batch.Select(n => n.StateKey).SequenceEqual(reference.Select(n => n.StateKey)))
                            throw new InvalidOperationException("Fully widened choices differ from the unsampled action order.");
                        (fullForks, fullBytes) = (forks, bytes);
                    }
                }
                finally { ReleaseDroppedSnapshots(batch, []); }
            }
            if (rows != 30 || firstBytes >= fullBytes || fullForks - firstForks != 11)
                throw new InvalidOperationException($"Deferred forks rows={rows} forks={fullForks}/{firstForks} bytes={fullBytes}/{firstBytes}.");
            _run.Policy = new PolicyExpansion(true);
            var noBottles = BuildIlsChildren(seed, seed, allowOptionalPotions: false);
            try
            {
                if (_run.Policy.Partial || noBottles.Count(c => c.Action!.CardId == "PREPARED") != 15)
                    throw new InvalidOperationException("The protected potion-free path was narrowed.");
            }
            finally { ReleaseDroppedSnapshots(noBottles, []); }
            return $"ChoiceForks:4/8/15:prefix=1:rows={rows}:forks={fullForks}/{firstForks}:bytes={fullBytes}/{firstBytes}:strict";
        }
        finally { _run.Policy = null; }
    }

    internal void VerifyTerminalSelectionForTesting()
    {
        var seed = CreateOpeningSearchSeed(Replay([]));
        var children = BuildTrajectoryChildren(seed);
        try
        {
            var win = children.Single(c => c.Action?.CardId == "PHOTON_CUT");
            if (!IsSimulatedVictory(win) || win.Action!.Choice != null || win.Action.NestedChoices is { Count: > 0 })
                throw new InvalidOperationException("A lethal hit must finish before FromHand.");
            var replayed = Replay([win.Action], validateSelections: true);
            try { AssertIncrementalEquivalent(win.Action, [win.Action], win.Snapshot, replayed); }
            finally { replayed.ReleaseSimulator(); }
        }
        finally
        {
            ReleaseDroppedSnapshots(children, []);
            seed.Snapshot.ReleaseSimulator();
        }
    }

    internal void VerifyPolicyExpansionForTesting()
    {
        var seed = CreateOpeningSearchSeed(Replay([]));
        var reference = BuildTrajectoryChildren(seed);
        var expected = reference.Select(c => c.StateKey).ToArray();
        var options = new IlsOptions(0);
        try
        {
            if (reference.Any(c => c.Snapshot.ActionPrior != 0))
                throw new InvalidOperationException("The deterministic expansion inherited an auxiliary prior.");
            if (PolicyExpansion.For(options) != null ||
                PolicyExpansion.For(options with { Role = IlsRole.Rescue, Features = IlsFeatures.Widen }) != null)
                throw new InvalidOperationException("Policy enabled on the primary lane or without the policy flag.");
            CheckFirstVisit(options with { Role = IlsRole.Conserve }, partial: false);
            CheckFirstVisit(options with { Role = IlsRole.Explore, Features = IlsFeatures.Policy }, partial: false);
            CheckFirstVisit(options with { Role = IlsRole.Explore }, partial: true);
            var prior = _run.Policy = PolicyExpansion.For(options with { Role = IlsRole.Rescue })
                ?? throw new InvalidOperationException("Rescue lost its action prior.");
            HashSet<StateFingerprint> previous = [];
            for (int visit = 0; visit < 4; visit++)
            {
                int previousScores = prior.RoutedScores;
                var sample = BuildIlsChildren(seed, seed);
                try
                {
                    var current = sample.Select(c => c.StateKey).ToHashSet();
                    if (!previous.IsSubsetOf(current) || !current.IsSubsetOf(expected)
                        || !sample.Any(c => c.Action?.Kind == PlanActionKind.EndTurn)
                        || !sample.Any(c => c.Action?.CardId == "INFLAME")
                        || sample.Count(c => c.Action?.CardId == "HEADBUTT") != 2
                        || seed.Snapshot.ProjectedPlayerHp < seed.Snapshot.PlayerHp &&
                            !sample.Any(c => c.Action?.CardId == "DEFEND_IRONCLAD"))
                        throw new InvalidOperationException($"Policy dropped a protected move at visit {visit}.");
                    previous = current;
                    if (visit == 0 && (!prior.Partial || sample.Count == reference.Count))
                        throw new InvalidOperationException("Policy performed no pre-fork deferral.");
                    if (visit < 3) continue;
                    if (prior.Partial || !sample.Select(c => c.StateKey).SequenceEqual(expected))
                        throw new InvalidOperationException("Widened actions differ from exhaustive expansion.");
                    int routed = sample.Count(c => c.Action?.CardId is "HEADBUTT" or "QUASAR"
                        && c.Action.Choice != null);
                    if (prior.RoutedScores - previousScores < routed)
                        throw new InvalidOperationException($"Missing full-width selection scores: {prior.RoutedScores - previousScores}/{routed}.");
                    foreach (var id in new[] { "HEADBUTT", "QUASAR" })
                    {
                        var branches = sample.Where(c => c.Action?.CardId == id && c.Action.Choice != null).ToArray();
                        if (branches.Length < 2 || branches.Any(c => !float.IsFinite(c.Snapshot.ActionPrior))
                            || branches.All(c => c.Snapshot.ActionPrior == 0))
                            throw new InvalidOperationException($"Missing revealed priors for {id} ({branches.Length}).");
                        foreach (var branch in branches)
                        {
                            var replayed = Replay([branch.Action!], validateSelections: true);
                            try { AssertIncrementalEquivalent(branch.Action!, [branch.Action!], branch.Snapshot, replayed); }
                            finally { replayed.ReleaseSimulator(); }
                        }
                    }
                }
                finally { ReleaseDroppedSnapshots(sample, []); }
            }
            var zero = BuildIlsChildren(seed, seed, allowOptionalPotions: false);
            try
            {
                if (prior.Partial || !zero.Select(c => c.StateKey).SequenceEqual(
                    reference.Where(c => c.Action!.Kind != PlanActionKind.UsePotion).Select(c => c.StateKey)))
                    throw new InvalidOperationException("Dedicated no-potion probe was sampled.");
            }
            finally { ReleaseDroppedSnapshots(zero, []); }
        }
        finally
        {
            _run.Policy = null;
            ReleaseDroppedSnapshots(reference, []);
            seed.Snapshot.ReleaseSimulator();
        }

        void CheckFirstVisit(IlsOptions settings, bool partial)
        {
            var policy = _run.Policy = PolicyExpansion.For(settings)
                ?? throw new InvalidOperationException($"Missing prior for {settings.Role}.");
            var sample = BuildIlsChildren(seed, seed);
            try
            {
                if (policy.Partial != partial || (partial ? sample.Count >= expected.Length
                    : !sample.Select(c => c.StateKey).SequenceEqual(expected)))
                    throw new InvalidOperationException($"Wrong first-visit width for {settings.Role}.");
                if (!sample.Any(c => c.Action?.Kind == PlanActionKind.PlayCard && c.Snapshot.ActionPrior != 0)
                    || !partial && !sample.Any(c => c.Action?.Kind == PlanActionKind.UsePotion && c.Snapshot.ActionPrior != 0))
                    throw new InvalidOperationException($"Missing action scores for {settings.Role}.");
            }
            finally { ReleaseDroppedSnapshots(sample, []); }
        }
    }
}
