using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // A hand delta loses draws paid for by discards/exhausts. The branch counters
    // survive a checkpoint or a released prefix, and reset at the turn boundary.
    private (int Drawn, int Exhausted) IlsActionFlow(SearchNode parent, SearchNode child)
    {
        if (child.Turn != parent.Turn) return default;
        var before = parent.Snapshot.TurnFlow;
        var after = child.Snapshot.TurnFlow;
        return (Math.Max(0, after.Drawn - before.Drawn), Math.Max(0, after.Exhausted - before.Exhausted));
    }

    private bool IsIlsPotionLink(SearchNode parent, SearchNode child)
    {
        if (child.Turn != parent.Turn || child.Action is not { Kind: PlanActionKind.UsePotion } move)
            return false;
        var before = parent.Snapshot;
        var after = child.Snapshot;
        if (after.PotionEnablesFollowUp || after.Energy > before.Energy || after.Stars > before.Stars
            || after.HandCount > before.HandCount || after.ZeroCostPlayableCount > before.ZeroCostPlayableCount
            || after.PlayableAttackCount > before.PlayableAttackCount || CountChosenPowers(move) > 0
            || after.ShufflesCrossed > before.ShufflesCrossed || after.TurnFlow.DrawPile < before.TurnFlow.DrawPile
            || IlsActionFlow(parent, child) != default || after.RelicCounters.CounterValues != before.RelicCounters.CounterValues)
            return true;

        // Capture while both simulators are live. The turn cache can return
        // only the frozen score, so Pick and opening macros also use the flag.
        if (!before.HasSimulator || !after.HasSimulator) return false;
        var a = before.Simulator;
        var b = after.Simulator;
        var oldCombat = (SimulatedCombatState)a.State.CombatState;
        var newCombat = (SimulatedCombatState)b.State.CombatState;
        if (oldCombat.ReadValueEngine(a, _player.Creature).Progress != newCombat.ReadValueEngine(b, _player.Creature).Progress)
            return true;
        var relics = oldCombat.RelicsOf(_player);
        for (int i = 0; i < relics.Count; i++)
        {
            var relic = relics[i];
            if (RelicCounterCatalog.Identify(relic) is { } id && id != RelicCounterId.MeatOnTheBone
                && oldCombat.ReadRelicCounter(a, relic) != newCombat.ReadRelicCounter(b, relic))
                return true;
        }

        // A discount from two to one can unlock a sequence without creating
        // any zero-cost cards. Match physical cards across the fork.
        var oldState = a.State.GetPlayerCombatState(_player);
        var newState = b.State.GetPlayerCombatState(_player);
        var oldHand = oldState.Hand.Cards;
        var newHand = newState.Hand.Cards;
        for (int i = 0; i < newHand.Count; i++)
        {
            var card = newHand[i];
            for (int j = 0; j < oldHand.Count; j++)
            {
                var old = oldHand[j];
                if (!ReferenceEquals(old.Original, card.Original)) continue;
                if (card.GetEnergyCostWithModifiers(b, newState) < old.GetEnergyCostWithModifiers(a, oldState)
                    || card.GetStarCostWithModifiers(b, newState) < old.GetStarCostWithModifiers(a, oldState))
                    return true;
                break;
            }
        }
        return false;
    }

    private static int CountChosenPowers(PlanAction move)
    {
        int count = Count(move.Choice);
        if (move.NestedChoices != null)
            foreach (var nested in move.NestedChoices) count += Count(nested);
        return count;

        static int Count(PlanCardChoice? choice)
        {
            if (choice?.Effect is not (PlanChoiceEffect.GenerateToHand or PlanChoiceEffect.MoveToHand
                or PlanChoiceEffect.MoveToHandFreeThisTurn or PlanChoiceEffect.SetFreeThisCombat)) return 0;
            int powers = 0;
            foreach (var card in choice.Cards)
                if (PowerCardIds.Value.Contains(card.CardId)) powers++;
            return powers;
        }
    }

    // The development reference only nominates a cut. All suffixes go through the
    // same rollout, proof machinery and full victory comparator as single moves.
    private sealed class IlsJointTrack
    {
        private List<SearchNode>? opening;
        private double openingScore;
        private Random? perturbations;
        private int trials, combos, rebuilds, unlocks, earlyFirst, earlySecond;

        internal string Summary => $"joint_trials={trials} joint_moves={combos} growth_repairs={rebuilds} " +
            $"potion_links={unlocks} early_cuts={earlyFirst},{earlySecond}";

        internal void ResetReference() => opening = null;

        // Keep the best realized setup independent of the winning path. A poor
        // first rollout from T2 must not erase an otherwise promising engine.
        internal void ConsiderOpening(List<SearchNode> path)
        {
            var root = path[0];
            var next = path[^1];
            if (next.IsTerminal || next.HasPredictionRisk || next.Turn != root.Turn + 1) return;
            double score = BlockScore(root, next, 0, true, 1)
                + next.Snapshot.HandCount * 3 + next.Snapshot.Energy * 5;
            if (opening != null && score <= openingScore) return;
            opening = new(path);
            openingScore = score;
        }

        internal bool TryRepair(CombatBeamSolver solver, SearchNode root, List<SearchNode>? current,
            SearchNode? winner, IlsOptions options, int attempt, Func<SearchNode, List<SearchNode>?> expand,
            Func<bool> stop, out List<SearchNode>? proposal)
        {
            proposal = null;
            if (current is not { Count: > 2 } || attempt < 5) return false;
            bool expensive = (attempt & 7) == 1 && winner != null && ExpensiveWin(root, winner, solver.VictoryValue(winner));
            bool tempo = options.TacticalPreference == OpeningFamily.Tempo;
            if (!AdaptiveIlsSchedule.JointSlot(attempt, expensive || tempo)) return false;
            var random = perturbations ??= new Random(unchecked(options.Seed ^ 0x48534a54));
            // Stagger potion-led sequences across roles. Slot 1 is reserved for
            // costly wins even if most damage occurred many turns after setup.
            int cycle = attempt / 8 + (int)options.Role;
            bool rebuild = (attempt & 7) != 6;
            bool second = rebuild && ((attempt & 7) == 1 ? cycle % 2 == 1 : cycle % 4 == 3);
            bool link = rebuild && !second && cycle % 2 == 0;
            var reference = second && opening != null ? opening : current;
            int cut = rebuild ? 0 : ChooseIlsCut(reference, random, trials, options.Role);
            if (second)
            {
                while (cut < reference.Count && reference[cut].Turn == root.Turn) cut++;
                if (cut == reference.Count || reference[cut].IsTerminal) cut = 0;
            }
            if (!rebuild)
            {
                // A cut immediately before ending the turn rarely has two moves.
                while (cut > 0 && reference[cut - 1].Turn == reference[cut].Turn
                    && (cut + 2 >= reference.Count || reference[cut + 2].Turn != reference[cut].Turn)) cut--;
            }
            var anchor = reference[cut];
            int width = Math.Min(tempo ? 3 + trials % 2 : 2 + (trials + (int)options.Role) % 3,
                options.MaxActions - anchor.ActionCount);
            if (width < 2 || anchor.Turn - root.Turn >= options.MaxTurns || stop()) return false;
            trials++;
            if (rebuild)
            {
                if (cut == 0) earlyFirst++; else earlySecond++;
            }
            var starts = expand(anchor);
            if (starts == null) return true;
            SearchNode? best = null;
            double bestScore = double.NegativeInfinity;
            int bestLength = 0;
            try
            {
                var displaced = cut + 1 < reference.Count ? reference[cut + 1].Action : null;
                // Keep the enabling potion alive through a real follow-up. Its
                // resource cost is charged once at the end of the whole block.
                var opener = Pick(anchor, starts, random, rebuild, displaced, potionOnly: link)
                    ?? Pick(anchor, starts, random, rebuild, displaced);
                SearchNode? secondOpener = null;
                for (int branch = 0; branch < 3 && !stop(); branch++)
                {
                    var first = branch switch
                    {
                        0 => opener,
                        1 => secondOpener = Pick(anchor, starts, random, rebuild, displaced, except: opener),
                        _ => Pick(anchor, starts, random, !rebuild, displaced, except: opener, alsoExcept: secondOpener,
                            potionOnly: !link && cycle % 2 == 1),
                    };
                    if (first == null) continue;
                    var node = first;
                    int length = 1;
                    double intent = Commitment(first);
                    try
                    {
                        while (length < width && !node.IsTerminal && !stop())
                        {
                            var next = Advance(node, expand, random, rebuild || first.Action!.Kind == PlanActionKind.UsePotion);
                            if (next == null) break;
                            node = next;
                            intent += Commitment(node);
                            length++;
                        }
                        if (length >= 2 && !stop())
                        {
                            bool potion = first.Action!.Kind == PlanActionKind.UsePotion;
                            double score = BlockScore(anchor, node, intent, rebuild, potion ? .35 : 1);
                            if (score > bestScore)
                            {
                                best?.Snapshot.ReleaseSimulator();
                                best = node;
                                bestScore = score;
                                bestLength = length;
                            }
                        }
                    }
                    finally { if (!ReferenceEquals(node, best)) node.Snapshot.ReleaseSimulator(); }

                }
                if (best == null || stop()) return stop();

                var path = reference.GetRange(0, cut + 1);
                var last = best;
                for (int i = 0; i < bestLength; i++)
                {
                    path.Add(last);
                    last = last.Parent!;
                }
                path.Reverse(cut + 1, bestLength);
                combos++;
                if (path[cut + 1].Action!.Kind == PlanActionKind.UsePotion) unlocks++;
                if (rebuild)
                {
                    rebuilds++;
                    // Complete the setup turn with an independent development
                    // style. Never replay the old suffix over these new choices.
                    while (!best.IsTerminal && best.Turn == anchor.Turn && best.ActionCount < options.MaxActions
                        && !stop() && path.Count - cut <= 12)
                    {
                        var next = Advance(best, expand, random, true, allowPass: true);
                        if (next == null) break;
                        path.Add(next);
                        best = next;
                    }
                    if (cut == 0 && !stop()) ConsiderOpening(path);
                }
                if (!stop()) proposal = path;
                return true;
            }
            finally
            {
                ReleaseDroppedSnapshots(starts, []);
                if (proposal == null) best?.Snapshot.ReleaseSimulator();
            }
        }

        internal static bool ExpensiveWin(SearchNode root, SearchNode winner, VictoryResources resources)
        {
            int loss = winner.Snapshot.CumulativePlayerHpLost - root.Snapshot.CumulativePlayerHpLost;
            if (Math.Max(loss, resources.StrategicDeficit) + resources.PotionPrice >= Math.Max(8, root.Snapshot.PlayerHp / 4))
                return true;
            if (loss < 4 || winner.Turn < root.Turn + 6) return false;
            var start = winner;
            while (start.Parent is { } parent && parent.Turn >= root.Turn + 6) start = parent;
            return 2 * (winner.Snapshot.CumulativePlayerHpLost - start.Snapshot.CumulativePlayerHpLost) >= loss;
        }

        private static SearchNode? Advance(SearchNode node, Func<SearchNode, List<SearchNode>?> expand,
            Random random, bool rebuild, bool allowPass = false)
        {
            var children = expand(node);
            if (children == null) return null;
            SearchNode? chosen = null;
            try
            {
                chosen = Pick(node, children, random, rebuild, null, allowPass: allowPass);
                return chosen;
            }
            finally
            {
                ReleaseDroppedSnapshots(children, chosen == null ? [] : [chosen]);
                node.Snapshot.ReleaseSimulator();
            }
        }

        private static SearchNode? Pick(SearchNode node, List<SearchNode> children, Random random,
            bool rebuild, PlanAction? displaced, bool potionOnly = false,
            SearchNode? except = null, SearchNode? alsoExcept = null, bool allowPass = false)
        {
            SearchNode? selected = null, pass = null;
            double score = double.NegativeInfinity;
            PlanAction? previous = null;
            double jitter = 0;
            var before = node.Snapshot;
            foreach (var child in children)
            {
                if (child.Action is not { } move || ReferenceEquals(child, except) || ReferenceEquals(child, alsoExcept)
                    || SameIlsMove(move, displaced)
                    || child.IsTerminal || child.HasPredictionRisk || child.BoundaryReason != SearchBoundaryReason.None)
                    continue;
                if (child.Turn != node.Turn || !move.IsExecutable)
                {
                    if (allowPass && move.Kind == PlanActionKind.EndTurn && (pass == null || child.Score > pass.Score))
                        pass = child;
                    continue;
                }
                var after = child.Snapshot;
                if (potionOnly != (move.Kind == PlanActionKind.UsePotion)) continue;
                if (potionOnly && !after.PotionEnablesFollowUp) continue;
                if (previous == null || !SameIlsDescriptor(move, previous))
                    jitter = random.NextDouble() * (rebuild ? 12 : 24);
                previous = move;
                double gain = BlockScore(node, child, Commitment(child), rebuild, potionOnly ? 0 : 1)
                    + (after.HandCount - before.HandCount + (potionOnly ? 0 : 1)) * 5
                    + 5 * (after.Energy - before.Energy) + 2 * (after.Stars - before.Stars)
                    + jitter;
                if (gain > score) { score = gain; selected = child; }
            }
            return allowPass && pass != null && score < -4 ? pass : selected ?? pass;
        }

        private static double Commitment(SearchNode node) =>
            node.Snapshot.TacticalChoicePrior + node.Snapshot.ActionPrior + CountChosenPowers(node.Action!) * 15
            + (PowerCardIds.Value.Contains(node.Action!.CardId) ? 24 : 0);

        private static double BlockScore(SearchNode anchor, SearchNode last, double intent, bool rebuild, double priceWeight)
        {
            var before = anchor.Snapshot;
            var after = last.Snapshot;
            double growth = IlsGrowthPotential(last, before) + intent;
            int prevented = Math.Max(0, before.PlayerHp - before.ProjectedPlayerHp)
                - Math.Max(0, after.PlayerHp - after.ProjectedPlayerHp);
            return IlsDamageWindow.Gain(before, after) * (rebuild ? .65 : 1)
                + growth * (rebuild ? 1 : .4) + Math.Min(0, after.PlayerHp - before.PlayerHp) * 2
                + prevented * 1.5 - (last.PotionStrategicCost - anchor.PotionStrategicCost) * priceWeight;
        }
    }
}
