using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertPotionConservationAsync(CombatState combat, Player player)
    {
        await ClearOrderedEffectFixtureAsync(combat, player);
        await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Hand" });
        await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Draw" });
        SetEnergy(player, 3);
        foreach (var (potion, forced, neededForKill, expectOmission) in new[] {
            ("FLEX_POTION", false, false, true), ("ENERGY_POTION", false, false, true),
            ("FRUIT_JUICE", false, false, false), ("FLEX_POTION", true, false, false),
            ("FLEX_POTION", false, true, false)
        })
        {
            await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), neededForKill ? 17 : 12);
            foreach (var item in player.Potions.ToArray()) item.Discard();
            InjectPotionForTest(player, potion);
            var root = CombatRootSnapshot.Capture(combat);
            var names = SolverDisplayNames.Capture(combat);
            var policy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), combat, false, null) with
            {
                PotionPolicy = SolverPotionPolicy.Smart,
                PotionStrategy = new(SolverPotionPolicy.Smart, forced ? [new(0, potion, SolverPotionDirective.Force)] : []),
            };
            var damage = BattleDamageTracker.Observe(combat);
            await Task.Run(() => new CombatBeamSolver(root, names, damage, policy, CancellationToken.None)
                .VerifyPotionConservationForTesting(potion, neededForKill, expectOmission));
            _completedChecks.Add($"PotionConservation:{potion}:forced={forced}:neededForKill={neededForKill}:omitted={expectOmission}");
        }

        await InjectCardAsync(combat, player, new() { CardId = "SECRET_WEAPON", Pile = "Hand" });
        foreach (var item in player.Potions.ToArray()) item.Discard();
        InjectPotionForTest(player, "DROPLET_OF_PRECOGNITION");
        var choiceRoot = CombatRootSnapshot.Capture(combat);
        var choiceNames = SolverDisplayNames.Capture(combat);
        var choicePolicy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), combat, false, null) with
        {
            PotionPolicy = SolverPotionPolicy.Smart,
            PotionStrategy = new(SolverPotionPolicy.Smart, []),
        };
        var choiceDamage = BattleDamageTracker.Observe(combat);
        await Task.Run(() => new CombatBeamSolver(choiceRoot, choiceNames, choiceDamage, choicePolicy, CancellationToken.None)
            .VerifyOmissionChoicesForTesting());
        _completedChecks.Add("PotionConservation:targeted-replay:card+potion+stale-tokens+value-cache");
    }
    private async Task AssertTeamPotionConservationAsync(CombatState combat)
    {
        var player = combat.Players.Last();
        foreach (var p in combat.Players)
        {
            foreach (var item in p.Potions.ToArray()) item.Discard();
            await CreatureCmd.SetCurrentHp(p.Creature, p.Creature.MaxHp);
            SetEnergy(p, 3);
        }
        await CreatureCmd.SetCurrentHp(combat.Enemies.Single(), 1);
        foreach (var (potion, forced, shouldKeep) in new[] {
            ("BLOOD_POTION", false, true), ("FRUIT_JUICE", false, false), ("BLOOD_POTION", true, false)
        })
        {
            foreach (var item in player.Potions.ToArray()) item.Discard();
            InjectPotionForTest(player, potion);
            var root = TeamDecisionRoot.Capture(combat);
            var options = TeamSearchOptions.Default with
            {
                PotionDirectives = forced ? [new(player.NetId, 0, potion, SolverPotionDirective.Force)] : [],
            };
            await Task.Run(() => TeamPotionSearch.VerifySmartPotionOmission(root, options, player.NetId, potion, shouldKeep));
            _completedChecks.Add($"TeamPotionConservation:{potion}:forced={forced}:omitted={shouldKeep}");
        }
    }

}

internal sealed partial class CombatBeamSolver
{
    internal void VerifyPotionConservationForTesting(string potion, bool neededForKill, bool expected)
    {
        var snapshot = Replay([]);
        SearchNode node = new(null, 0, 0, 0, snapshot.Turn, SearchRouteTraits.None, 0, snapshot.Score, snapshot.StateKey,
            snapshot.HasRisk, snapshot.BoundaryReason, false, null, snapshot, CombatProgressState.Capture(snapshot));
        try
        {
            Step(PlanActionKind.PlayCard);
            if (!neededForKill) Step(PlanActionKind.UsePotion);
            Step(PlanActionKind.EndTurn);
            if (neededForKill) Step(PlanActionKind.UsePotion);
            Step(PlanActionKind.PlayCard);
            if (!IsSimulatedVictory(node)) throw new InvalidOperationException($"Nonwinning control for {potion}");
            int trials = 8;
            if (TryConserveSmartPotion(node, () => true, ref trials) != null || trials != 8)
                throw new InvalidOperationException("Expired search performed an omission trial");
            int expanded = _run.Expanded, transitions = _run.TransitionCount;
            var kept = TryConserveSmartPotion(node, () => false, ref trials);
            try
            {
                if ((kept != null) != expected || kept != null && (!IsSimulatedVictory(kept) || kept.PotionCount != 0 ||
                    kept.Snapshot.CumulativePlayerHpLost != node.Snapshot.CumulativePlayerHpLost || kept.Turn != node.Turn))
                    throw new InvalidOperationException($"Wrong omission decision for {potion}, expected {expected}");
                if (_run.Expanded != expanded || expected && !_includeTurnSetup && _run.TransitionCount - transitions != 2)
                    throw new InvalidOperationException($"Expected one transition per suffix action for {potion}");
            }
            finally { kept?.Snapshot.ReleaseSimulator(); }
        }
        finally { node.Snapshot.ReleaseSimulator(); }

        void Step(PlanActionKind kind)
        {
            var children = BuildTrajectoryChildren(node);
            if (node.ActionCount == 0)
            {
                var random = new Random(17);
                if (children.Count < 2 || children.Any(IsSimulatedVictory))
                    throw new InvalidOperationException("Resource probe requires nonlethal alternatives.");
                _ = ChooseIlsChild(children, node, random, 2, false, null, null, true,
                    role: IlsRole.Explore, resourceWalk: true);
                if (random.Next() != new Random(17).Next())
                    throw new InvalidOperationException("A deterministic resource probe changed the next exploration cut.");
            }
            var chosen = children.FirstOrDefault(n => n.Action?.Kind == kind &&
                (kind != PlanActionKind.PlayCard || n.Action.CardId == "STRIKE_IRONCLAD"));
            ReleaseDroppedSnapshots(children, chosen == null ? [] : [chosen]);
            if (chosen == null) throw new InvalidOperationException($"Fixture missing {kind} for {potion}");
            int forecast = Math.Max(0, chosen.Snapshot.PlayerHp - chosen.Snapshot.ProjectedPlayerHp);
            if (IlsResidualThreat(node, chosen, false) != forecast ||
                IlsResidualThreat(node, chosen, true) != (chosen.Turn == node.Turn ? forecast : 0))
                throw new InvalidOperationException("Potion and pass were priced across different attack windows.");
            if (node.ActionCount == 0)
            {
                var action = chosen.Action!;
                foreach (var invalid in new[]
                {
                    action with { TargetIndex = action.TargetIndex + 1 },
                    action with { TargetCombatId = null },
                    action with { CardStateOccurrence = action.CardStateOccurrence + 1 },
                    action with { Turn = action.Turn + 1 },
                })
                    if (ReplayOmissionStep(node, invalid) != null)
                        throw new InvalidOperationException("Accepted a stale directed replay action");
                VerifyReleasedValueHeads(node, chosen);
            }
            node.Snapshot.ReleaseSimulator();
            node = chosen;
        }
    }

    private static void VerifyReleasedValueHeads(SearchNode rootNode, SearchNode child)
    {
        Span<double> scores = stackalloc double[2];
        CombatValueGuidance.RankSolo([rootNode, child], scores, IlsRole.Rescue);
        double original = scores[0];
        var raw = rootNode.Snapshot.ValueHeads ?? throw new InvalidOperationException("Missing solo value heads");
        rootNode.Snapshot.ReleaseSimulator();
        var risky = rootNode with { HasPredictionRisk = true };
        CombatValueGuidance.RankSolo([rootNode, risky], scores, IlsRole.Rescue);
        if (scores[0] != original || scores[1] != 0 || !CombatValueGuidance.HasSoloValue(rootNode))
            throw new InvalidOperationException("Lost released-node value or ranked an unsafe branch");
        CombatValueGuidance.RankSolo([rootNode, child], scores, IlsRole.Conserve);
        double expected = CombatValueGuidance.Score(raw.WinLogit, raw.Loss, IlsRole.Conserve);
        double tail = CombatValueGuidance.Score(-13, 4, IlsRole.Conserve);
        if (tail <= CombatValueGuidance.Score(-14, 4, IlsRole.Conserve)
            || tail <= CombatValueGuidance.Score(-13, 5, IlsRole.Conserve))
            throw new InvalidOperationException("Boss-scale forecasts must retain both cost and survival gradients.");
        if (scores[0] != expected || ChooseIlsCut([rootNode, risky, rootNode, child], new Random(1), 2, IlsRole.Conserve) != 1)
            throw new InvalidOperationException("Cut ranking did not use the released-node heads for Conserve");
    }

    internal void VerifyOmissionChoicesForTesting()
    {
        var snapshot = Replay([]);
        SearchNode start = new(null, 0, 0, 0, snapshot.Turn, SearchRouteTraits.None, 0, snapshot.Score, snapshot.StateKey,
            snapshot.HasRisk, snapshot.BoundaryReason, false, null, snapshot, CombatProgressState.Capture(snapshot));
        var controls = BuildTrajectoryChildren(start);
        try
        {
            foreach (var kind in new[] { PlanActionKind.PlayCard, PlanActionKind.UsePotion })
            {
                var control = controls.First(c => c.Action?.Kind == kind && c.Action.Choice?.Cards.Count == 1);
                var action = control.Action!;
                var choice = action.Choice!;
                var token = choice.Cards[0];
                int transitions = _run.TransitionCount;
                var direct = ReplayOmissionStep(start, action)
                    ?? throw new InvalidOperationException($"Rejected a legal {kind} choice");
                try
                {
                    AssertIncrementalEquivalent(action, [action], direct.Snapshot, control.Snapshot);
                    if (_run.TransitionCount != transitions + 1)
                        throw new InvalidOperationException($"Replayed {kind} siblings");
                }
                finally { direct.Snapshot.ReleaseSimulator(); }
                foreach (var invalid in new[]
                {
                    choice with { Cards = [] },
                    choice with { Cards = [token with { StateKey = token.StateKey + "!" }] },
                    choice with { Cards = [token with { SourceOccurrence = token.SourceOccurrence + 1 }] },
                    choice with { Cards = [token with { OptionOccurrence = token.OptionOccurrence + 1 }] },
                    choice with { Cards = [token, token] },
                    choice with { ContextId = "obsolete" },
                })
                    if (ReplayOmissionStep(start, action with { Choice = invalid }) != null)
                        throw new InvalidOperationException($"Accepted an invalid {kind} choice");
            }
        }
        finally { ReleaseDroppedSnapshots(controls, []); snapshot.ReleaseSimulator(); }
    }
}

internal static partial class TeamPotionSearch
{
    internal static void VerifySmartPotionOmission(TeamDecisionRoot root, TeamSearchOptions options, ulong actor,
        string potion, bool shouldKeep)
    {
        var state = root.NativeRoot!.ForSearch(options, null);
        var drink = state.Successors(default).First(x => x.Action.Kind == "Potion" && x.Action.ActorId == actor &&
            x.Action.ItemId == potion);
        var hit = drink.Branch.Successors(default).First(x => x.Action.Kind == "Card" && x.Branch.Won);
        var first = new Step(state, [], 0, state.Members());
        var baseline = RestoreWinningRoute(root, first, [drink.Action, hit.Action], default)
            ?? throw new InvalidOperationException("No team victory baseline");
        int work = 0, trials = 8;
        var candidate = TryConserveTeamPotion(root, baseline, options, 10, ref work, ref trials, default);
        if ((candidate != null) != shouldKeep || candidate != null &&
            (!candidate[^1].State.Won || candidate[^1].Potions != 0 || candidate[^1].Loss != baseline[^1].Loss))
            throw new InvalidOperationException($"Wrong team omission decision for {potion}, expected {shouldKeep}");
        if (!shouldKeep) return;
        var normal = Search(root, 1, TimeSpan.FromSeconds(3), default, null, 17, options, [drink.Action, hit.Action], 1);
        if (!normal.Won || normal.Actions.Any(a => a.Kind == "Potion") || !normal.Actions.Any(a => a.ActorId == hit.Action.ActorId))
            throw new InvalidOperationException("Team normal entry did not publish the cheaper audited route");
    }
}
