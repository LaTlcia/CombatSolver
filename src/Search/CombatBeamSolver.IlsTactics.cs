using System.Diagnostics;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // These are bounded proposal walks. Neither the restricted children nor the
    // approximate ordering below can become proof edges or a pruning bound.
    private sealed partial class TacticalWalk(CombatBeamSolver solver, IlsOptions options, Stopwatch clock)
    {
        private readonly record struct Rated(SearchNode Node, double Rank, Shape Shape, int Powers = 0,
            double Ramp = 0, float Held = 0, int Price = 0);
        private readonly record struct Shape(int Hp, int Threat, int Enemy, int Pending, int Energy, int Hand,
            int Draw, int Powers, uint? Focus, int Access, int Weak);
        private readonly record struct TradeWindow(SearchNode Witness, int PriceLimit)
        {
            // The cut may already include purchases. Only the incremental
            // price competes with the damage preventable in this window.
            internal bool Admit(int paid, int total, out int extra)
            {
                extra = total - paid;
                return extra <= PriceLimit;
            }
        }
        private List<Rated> active = [], next = [], settled = [];
        private PolicyExpansion? sampler;
        private readonly List<SearchNode> batch = new(32);
        private SearchNode? reviewed;
        private int cuts, spent, nextCheck, attempt;
        private long setupWork, fineWork;
        private int improvements, openings, trades, tradeWins;
        private long tradeWork;
        private SearchNode? lastTrade;
        private bool tradeExhausted;
        internal string Summary => $"setup_work={setupWork} setup_wins={openings} fine_cuts={spent} fine_work={fineWork} fine_wins={improvements}" +
            $" trade_cuts={trades} trade_work={tradeWork} trade_wins={tradeWins}";

        internal static bool IsDevelopment(SearchNode root, CombatBeamSolver solver)
        {
            var s = root.Snapshot;
            if (s.AliveEnemyCount < 2 || !s.HasSimulator || s.HandCount == 0 ||
                s.LiveDeckSize < 3 * s.HandCount || OpeningTactics.RequiresPressureProbe(s)) return false;
            var pc = s.Simulator.State.GetPlayerCombatState(solver._player);
            int powers = 0;
            foreach (var card in pc.Hand.Cards)
                if (card.Preview.Type == CardType.Power) powers++;
            if (powers >= 2) return true;
            if (powers == 0) return false;
            foreach (var card in pc.DrawPile.Cards)
                if (card.Preview.Type == CardType.Power && ++powers >= 2) return true;
            return false;
        }

        // A narrow complete play-through on the conserving helper. Allow one
        // setup potion and at most one follow-up under pressure. For sleeping
        // enemies, try a separate line that banks draws until the last setup turn.
        internal void Start(SearchNode root, Func<bool> stop, Func<SearchNode, bool> before,
            Action<SearchNode> after, Action<SearchNode> observe)
        {
            if (options.Role != IlsRole.Conserve || options.TacticalPreference != null ||
                !root.Snapshot.HasSimulator || stop()) return;
            int budget = solver._profile.SoftTimeBudgetMilliseconds;
            if (OpeningTactics.Sleep(root.Snapshot) > 1 && !OpeningTactics.RequiresPressureProbe(root.Snapshot))
            {
                // A sleeping target alone does not justify displacing the first
                // repair on tight clocks. The ordinary Cycle lead still runs.
                if (budget < 2500) return;
                setupWork = Run(root, 3, Math.Min(budget, 3000), budget / 3, false,
                    stop, before, after, observe, holdTempo: true);
                return;
            }
            if (!IsDevelopment(root, solver)) return;
            // Spend a slice of this helper alone. Alternate control and
            // engine leads instead of widening every hand.
            int quota = Math.Min(budget, 1700);
            // On a sprint reserve most of the lane for completing the
            // first settled opening received from the producer.
            long deadline = clock.ElapsedMilliseconds + budget / (budget < 2500 ? 5 : 3);
            for (attempt = 0; attempt < 2 && quota - setupWork >= 300; ++attempt)
            {
                int left = (int)(deadline - clock.ElapsedMilliseconds);
                if (left <= 0 || stop()) break;
                setupWork += Run(root, attempt + 1, quota - (int)setupWork, left, true,
                    stop, before, after, observe);
            }
        }

        // The usual omission/insert audit cannot replace a fully spent turn.
        // Branch from the settled hand *before* the loss, including the prior
        // draw cycle. Keep every earlier choice fixed, even when it cost HP.
        internal void Refine(SearchNode win, Func<bool> stop, Func<SearchNode, bool> before,
            Action<SearchNode> after, Action<SearchNode> observe)
        {
            bool sprint = solver._profile.SoftTimeBudgetMilliseconds < 2500;
            if (win.Snapshot.CumulativePlayerHpLost == 0 || spent >= (sprint ? 1 : 8) ||
                solver._run.TransitionCount < nextCheck || stop()) return;
            if (!ReferenceEquals(win, reviewed)) (reviewed, cuts) = (win, 0);
            if (cuts >= 4 || WinCost.PolicyOptimal(solver.LossWinCost(win))) return;
            int remaining = solver._profile.SoftTimeBudgetMilliseconds - (int)clock.ElapsedMilliseconds;
            if (remaining < 200) return;
            // Do not let the first expensive witness spend the entire search.
            bool early = spent == 0 && win.PotionCount == 0;
            int credit = Math.Min(12_288, (solver._run.TransitionCount - (int)fineWork) / (early ? 2 : 3));
            int reserve = sprint ? 640 : win.PotionCount != 0 ? 1450 : early ? 1800 : 2850;
            if (credit - fineWork < reserve) return;
            SearchNode? first = null, worst = null, last = null;
            int maximum = 0;
            for (var n = win; n.Parent is { } p; n = p)
            {
                int loss = n.Snapshot.CumulativePlayerHpLost - p.Snapshot.CumulativePlayerHpLost;
                if (loss <= 0 || win.PotionCount != 0 && (p.PotionCount == 0 || p.Turn <= solver._startTurnNumber)) continue;
                last ??= p;
                first = p;
                if (loss >= maximum) (maximum, worst) = (loss, p);
            }
            if (first == null) { cuts = 4; return; }
            int slot = (cuts++ + (win.PotionCount == 0 && first.Turn == solver._startTurnNumber ? 2 :
                (int)options.Role - 1)) % 4;
            var anchor = slot < 2 || ReferenceEquals(worst, first) ? first : worst!;
            int turn = anchor.Turn - (slot % 2);
            // Adjacent hits often duplicate the earlier cut. Walk back an
            // extra hand instead, and let the late pass see every discard.
            bool tail = !sprint && win.PotionCount == 0 && first.Turn > solver._startTurnNumber && cuts > 1;
            if (tail)
            {
                turn = RepairTurn(first.Turn, worst!.Turn, last!.Turn, slot, solver._startTurnNumber);
                if (turn < solver._startTurnNumber) return;
                anchor = last!;
            }
            while (anchor.Parent is { } p && p.Turn >= turn) anchor = p;
            if (anchor.IsTerminal || anchor.ActionCount < solver._fixedPrefixActions.Count) return;
            // Avoid restarting twice on the very first hand when the first
            // damage was already taken there and has no earlier cycle.
            if (slot % 2 != 0 && turn < solver._startTurnNumber) return;
            int width = sprint ? 2 : slot % 2 == 0 ? 4 : 5;
            int limit = Math.Min(sprint ? 1024 : 4608, credit - (int)fineWork);
            spent++;
            fineWork += Run(anchor, width, limit, remaining / 3, setup: false, stop, before, after, observe, tail: tail);
            nextCheck = solver._run.TransitionCount + 512;
        }

        private static int RepairTurn(int first, int worst, int last, int slot, int start)
        {
            ReadOnlySpan<int> turns = [first, first - 1, worst, worst - 1, last, last - 1, first - 2, first - 3];
            for (int i = 0; i < turns.Length; ++i)
                if (turns[i] >= start && !turns[..i].Contains(turns[i]) && slot-- == 0) return turns[i];
            return start - 1;
        }

        // Try a new or retimed purchase against a complete win.
        // A two-turn loss window lets a lasting debuff start before the
        // largest hit. A separate cut can unlock an early engine. Neither
        // projection changes the witness or the terminal comparison.
        internal void Trade(SearchNode win, Func<bool> stop, Func<SearchNode, bool> before,
            Action<SearchNode> after, Action<SearchNode> observe)
        {
            int budget = solver._profile.SoftTimeBudgetMilliseconds;
            if (budget < 2500 || (spent == 0 && win.PotionCount == 0) || trades >= 2 || tradeExhausted || solver._potionStrategy.HasForcedDirectives ||
                win.Snapshot.CumulativePlayerHpLost == 0 || stop()) return;
            int ordinary = solver._run.TransitionCount - (int)fineWork;
            int limit = (int)Math.Min(Math.Min(12_288, ordinary / 3) - fineWork, ordinary / 8 - tradeWork);
            int remaining = budget - (int)clock.ElapsedMilliseconds;
            bool engine = trades == 1 && ReferenceEquals(lastTrade, win);
            if (limit < (engine ? 900 : 384) || remaining < 200) return;
            SearchNode? cut = null;
            int nextLoss = 0, largest = 0;
            for (var node = win; node.Parent is { } parent; node = parent)
            {
                if (engine)
                {
                    if (node.Turn == solver._startTurnNumber && node.Action is { Kind: PlanActionKind.PlayCard } action &&
                        PowerCardIds.Value.Contains(action.CardId) && node.Snapshot.HandCount > 0)
                        cut = node;
                    continue;
                }
                if (node.Action?.Kind != PlanActionKind.EndTurn) continue;
                int loss = node.Snapshot.CumulativePlayerHpLost - parent.Snapshot.CumulativePlayerHpLost;
                if (loss > 0 && loss + nextLoss > largest)
                    (cut, largest) = (parent, loss + nextLoss);
                nextLoss = loss;
            }
            if (cut == null) { tradeExhausted = true; return; }
            int price = engine ? win.Snapshot.CumulativePlayerHpLost : largest;
            // A paid line can also move a later bottle forward. It is not
            // an additional charge if that use vanishes from the suffix.
            if (win.PotionCount > cut.PotionCount)
                price += Math.Max(0, solver.VictoryValue(win).PotionPrice - solver.VictoryValue(cut).PotionPrice);
            lastTrade = win;
            trades++;
            long used = Run(cut, 2, Math.Min(limit, engine ? 1800 : 1024), remaining / 5,
                engine, stop, before, after, observe, trade: new TradeWindow(win, price));
            tradeWork += used;
            fineWork += used;
        }

        private long Run(SearchNode start, int width, int limit, int milliseconds, bool setup,
            Func<bool> stop, Func<SearchNode, bool> before, Action<SearchNode> after, Action<SearchNode> observe,
            bool holdTempo = false, bool tail = false, TradeWindow? trade = null)
        {
            long begin = solver._simulatedActionWork!.Total;
            long deadline = clock.ElapsedMilliseconds + milliseconds;
            int end = Math.Min(start.Turn + (setup || holdTempo ? 10 : 8), solver._startTurnNumber + options.MaxTurns);
            bool Done() => stop() || solver._simulatedActionWork.Total - begin >= limit ||
                clock.ElapsedMilliseconds >= deadline;
            sampler ??= PolicyExpansion.For(options with { Role = IlsRole.Explore });
            var initial = solver.RefreshReleasedFallback(start);
            var tactic = setup ? default : OpeningTactics.Capture(solver, initial.Snapshot);
            int paidBefore = trade.HasValue ? solver.VictoryValue(initial).PotionPrice : 0;
            // The caller may retain the starting node for regular ILS. Only
            // its private rehydration, if any, belongs to this walk.
            active.Add(new(initial, 0, default));
            try
            {
                if (initial.StateKey != start.StateKey)
                    throw new InvalidOperationException("Damage repair changed its anchor.");
                for (int turn = start.Turn; turn < end && active.Count != 0; ++turn)
                {
                    bool wait = holdTempo && turn - start.Turn + 1 < tactic.Asleep;
                    // Until the first real damage window, do not spend seats on
                    // permutations of unused defence. Keep diversity for the race.
                    int activeWidth = wait ? 1 : width;
                    for (int depth = 0; depth < 16 && active.Count != 0; ++depth)
                    {
                        foreach (var line in active)
                        {
                            if (Done()) return solver._simulatedActionWork.Total - begin;
                            SearchNode parent = line.Node;
                            if (parent.ActionCount >= options.MaxActions) continue;
                            if (!before(parent)) return solver._simulatedActionWork.Total - begin;
                            bool buying = trade.HasValue && ReferenceEquals(parent, initial);
                            bool drink = buying || trade == null && setup && attempt == 0 && parent.Snapshot.HandCount > 0 &&
                                (turn == start.Turn && parent.PotionCount == 0 && depth == 2 ||
                                turn > start.Turn && parent.PotionCount < 2 && depth == 0 && parent.Snapshot.ProjectedPlayerHp < parent.Snapshot.PlayerHp &&
                                parent.Snapshot.Energy > 0);
                            solver.BuildTrajectoryChildren(parent, allowOptionalPotions: drink, prior: buying ? null : sampler,
                                scratch: batch, sampleSelections: !tail);
                            try
                            {
                                if (setup) CardChoiceSupport.CaptureTacticalPriors(batch, solver._player);
                                foreach (var child in batch)
                                {
                                    if (child.HasPredictionRisk || child.BoundaryReason != SearchBoundaryReason.None)
                                        continue;
                                    int price = line.Price;
                                    if (buying)
                                    {
                                        if (child.Action is not { Kind: PlanActionKind.UsePotion } move ||
                                            solver._potionStrategy.Resolve(move.PotionSlot, move.PotionId) != SolverPotionDirective.Smart)
                                            continue;
                                        if (!trade!.Value.Admit(paidBefore, solver.VictoryValue(child).PotionPrice, out price))
                                            continue;
                                        if (!child.IsTerminal && !setup && child.Snapshot.ProjectedPlayerHp <= parent.Snapshot.ProjectedPlayerHp)
                                            continue;
                                    }
                                    if (child.IsTerminal) Offer(child);
                                    else if (wait && (child.Snapshot.EnemyHp < initial.Snapshot.EnemyHp ||
                                        OpeningTactics.Sleep(child.Snapshot) == 0 ||
                                        child.Snapshot.DamageWindow.Pending > initial.Snapshot.DamageWindow.Pending ||
                                        child.Turn == turn && child.Snapshot.TurnFlow.Drawn > parent.Snapshot.TurnFlow.Drawn))
                                        continue;
                                    else if (setup && turn == start.Turn && child.Action?.Kind == PlanActionKind.UsePotion &&
                                        !solver.IsIlsPotionLink(parent, child) && !solver.IsRequiredPotion(parent, child.Action))
                                        continue;
                                    else if (child.Turn == turn) Keep(next, child, activeWidth, setup, false, line, initial.Snapshot, tactic, holdTempo, tail, price);
                                    else if (child.Turn == turn + 1) Keep(settled, child, activeWidth, setup, true, line, initial.Snapshot, tactic, holdTempo, tail, price);
                                }
                                after(parent);
                                if (buying)
                                    foreach (var pick in next) ReplaySuffix(pick.Node, trade!.Value.Witness);
                            }
                            finally
                            {
                                foreach (var child in batch)
                                    if (!Contains(next, child) && !Contains(settled, child))
                                        child.Snapshot.ReleaseSimulator();
                                batch.Clear();
                            }
                        }
                        Release(active, start);
                        (active, next) = (next, active);
                    }
                    Release(active);
                    (active, settled) = (settled, active);
                }
            }
            finally
            {
                Release(active, start);
                Release(next);
                Release(settled);
            }
            return solver._simulatedActionWork.Total - begin;

            void ReplaySuffix(SearchNode paid, SearchNode original)
            {
                var cursor = paid;
                try
                {
                    var actions = original.Actions;
                    var moved = paid.Action!;
                    bool replaced = false;
                    for (int i = start.ActionCount; i < actions.Count && !cursor.IsTerminal; ++i)
                    {
                        if (Done() || cursor.ActionCount >= options.MaxActions ||
                            cursor.Turn - solver._startTurnNumber >= options.MaxTurns) return;
                        // Omit at most one superseded use of this bottle.
                        // Never swallow a turn boundary or a pending response.
                        var step = actions[i];
                        if (!replaced && IsSuperseded(moved, step))
                        {
                            replaced = true;
                            continue;
                        }
                        var child = solver.ReplayOmissionStep(cursor, step);
                        if (child == null) return;
                        if (!ReferenceEquals(cursor, paid)) cursor.Snapshot.ReleaseSimulator();
                        cursor = child;
                    }
                    if (cursor.IsTerminal) Offer(cursor);
                }
                finally { if (!ReferenceEquals(cursor, paid)) cursor.Snapshot.ReleaseSimulator(); }
            }

            void Offer(SearchNode child)
            {
                if (!solver.EligibleLossWin(child)) return;
                var cost = solver.LossWinCost(child);
                if (solver._lossFirstBest is { } best && cost.CompareTo(solver.LossWinCost(best)) >= 0 ||
                    solver._simulatedActionWork.Total - begin + child.ActionCount > limit || Done()) return;
                var replay = solver.Replay(child.Actions, validateSelections: true, allowExecutionCapture: false);
                try
                {
                    solver.AssertIncrementalEquivalent(child.Action!, child.Actions, child.Snapshot, replay);
                    if (solver.LossWinCost(child with { Snapshot = replay }) != cost)
                        throw new InvalidOperationException("Tactical win changed cost after replay.");
                    if (stop()) return;
                    observe(child);
                    if (trade != null) tradeWins++;
                    else if (setup || holdTempo) openings++; else improvements++;
                }
                finally { replay.ReleaseSimulator(); }
            }
        }

        private static bool IsSuperseded(PlanAction moved, PlanAction original) =>
            original.Kind == PlanActionKind.UsePotion && original.PotionSlot == moved.PotionSlot &&
            original.PotionId == moved.PotionId && !original.EndsPlayerTurn &&
            original.TurnStartChoices is not { Count: > 0 };

        private static bool Contains(List<Rated> list, SearchNode node)
        {
            for (int i = 0; i < list.Count; ++i)
                if (ReferenceEquals(list[i].Node, node)) return true;
            return false;
        }

        private static void Release(List<Rated> list, SearchNode? borrowed = null)
        {
            foreach (var line in list)
                if (!ReferenceEquals(line.Node, borrowed)) line.Node.Snapshot.ReleaseSimulator();
            list.Clear();
        }

        // Diversity is solely for allocating rollout seats. No equality claim
        // is made about boards with similar visible totals.
        private void Keep(List<Rated> list, SearchNode node, int width, bool setup, bool crossed,
            Rated prior, SimulationSnapshot root, OpeningTactics tactic, bool holdTempo, bool tail, int price)
        {
            var s = node.Snapshot;
            int incoming = Math.Max(0, s.PlayerHp - s.ProjectedPlayerHp);
            int pending = Math.Min(s.EnemyHp, s.DamageWindow.Pending);
            int growth = IlsDamageWindow.SetupValue(s);
            double risk = s.CumulativePlayerHpLost + (crossed ? .15 : 1) * incoming;
            double ramp = prior.Ramp;
            int powers = prior.Powers;
            float held = 0;
            double rank;
            if (setup)
            {
                bool opening = node.Action!.Turn == root.Turn;
                bool power = node.Action.Kind == PlanActionKind.PlayCard && PowerCardIds.Value.Contains(node.Action.CardId);
                if (power) powers++;
                double setupHand = opening && !crossed ? OpeningLine.HandSetup(solver, s, false, 0) : 0;
                double focus = OpeningLine.FocusGain(root, s);
                // Early engines pay for subsequent generators, while retaining
                // a distinct draw/control lead for the wider setup pass.
                if (opening && power) ramp += 32d / (node.ActionCount + 1);
                // Always grade at the same enemy boundary. Reward a
                // paid setup once and stop rewarding stockpiled stats when a
                // low-HP enemy can instead be removed from the rotation.
                bool control = attempt == 0;
                double priority = 0;
                if (opening && !crossed)
                {
                    // Lead with control in one pass. Other passes race to
                    // deploy the engine, then create a cheap second payoff.
                    bool draw = s.TurnFlow.Drawn > prior.Node.Snapshot.TurnFlow.Drawn;
                    held = draw ? 0 : prior.Held;
                    if (control && prior.Held > 0)
                    {
                        // Preserve the previous control investment until the next
                        // draw. A second topdeck can strand it below the draw.
                        if (draw && prior.Powers > 0 && s.Energy >= prior.Node.Snapshot.Energy)
                            priority += 2 * prior.Held;
                        if (s.TacticalChoicePrior > 0 && !draw) priority -= 4 * prior.Held;
                    }
                    if (s.TacticalChoicePrior > 0) held = s.TacticalChoicePrior;
                    if (control && node.Action.Choice?.Effect == PlanChoiceEffect.MoveToDrawTop && node.ActionCount > 1)
                        priority += draw ? 3 * s.ZeroCostPlayableCount + 5 * s.PlayableAttackCount :
                            s.Energy < prior.Node.Snapshot.Energy ? -40 : 0;
                    if (control && draw && prior.Powers > 0 && prior.Held == 0 &&
                        node.Action.Choice?.Effect != PlanChoiceEffect.MoveToDrawTop)
                        priority += 14;
                    if (control && node.ActionCount == 1 && s.TacticalChoicePrior > 0)
                        priority += 110 - focus;
                    if (power && powers == 1) priority += 60;
                    if (power && powers > 1 && control && prior.Held > 0) priority -= 14;
                    if (node.Action.Kind == PlanActionKind.UsePotion) priority += 20;
                    if (node.Action.Choice?.Effect == PlanChoiceEffect.GenerateToHand)
                        priority += control ? 25 : 10;
                    priority += .4 * s.ReachableHandValue;
                    if (control) priority += Math.Min(20, prior.Node.Snapshot.EnemyHp - s.EnemyHp);
                }
                double setupGain = Math.Min(80, growth) * (opening ? .45 : .12) + .35 * s.RetainedAttackValue;
                double danger = opening ? 1.2 : 4.5 + attempt;
                rank = (root.EnemyHp - s.EnemyHp) + pending + (opening ? 0 : 2) * focus - 125 * s.AliveEnemyCount
                    - danger * risk + Math.Min(10, s.HandCount) * (crossed ? 4 : 1)
                    + Math.Min(10, s.Energy) * (crossed ? 8 : 3) + 2 * s.Stars + 2 * s.ZeroCostPlayableCount
                    + setupGain + 6 * s.EnemyVulnerableTurns + 4 * s.EnemyWeakTurns
                    - (price > 0 ? 2 * price : (opening ? .7 : 1.8) * s.PotionStrategicCost) + (opening ? 32 : 8) * powers
                    + (opening ? ramp : 0) + priority + 1.35 * setupHand + Math.Max(0, s.TacticalChoicePrior)
                    + (opening ? 20 : 1) * CountChosenPowers(node.Action)
                    + (crossed ? CombatValueGuidance.RankOpening(node) : attempt * s.ActionPrior);
                if (!opening && !crossed && s.Energy > 0)
                    rank += Math.Min(30, s.ReachableHandValue) * .4;
            }
            else
            {
                double access = tactic.Access(solver, s, out double progress);
                // Once delayed damage already covers the target, a lower
                // remaining life total must still win a tie.
                rank = -1.4 * s.EnemyHp + 1.3 * pending - 7 * risk + .3 * growth
                    + (crossed ? 5 : 2) * s.HandCount + (crossed ? 7 : 3) * s.Energy
                    + 2 * s.ZeroCostPlayableCount + .25 * s.ReachableHandValue + 3 * s.EnemyWeakTurns
                    + 3 * s.EnemyStrengthSuppression
                    + (pending >= s.EnemyHp ? 0 : .75 * access) + 6 * progress + Math.Min(0, s.TacticalChoicePrior);
                // During a race, protect a second cycle even when a straight
                // damage move scores better before the cards are actually drawn.
                if (holdTempo && pending < s.EnemyHp)
                {
                    rank += .65 * Math.Min(pending, s.EnemyHp - pending);
                    if (!crossed && s.Turn >= root.Turn + tactic.Asleep)
                        rank += 2 * Math.Min(s.TurnFlow.Drawn, root.LiveDeckSize);
                }
            }
            if (!setup) rank -= 7d * price;
            if (tail) rank -= 3 * risk;
            var shape = new Shape(s.PlayerHp, incoming, s.EnemyHp, pending, s.Energy,
                s.HandCount, s.TurnFlow.DrawPile, growth + powers, s.FocusTargetCombatId,
                tail ? s.ReachableHandValue : 0, tail ? s.EnemyWeakTurns : 0);
            int slot = -1, worst = 0;
            for (int i = 0; i < list.Count; ++i)
            {
                if (list[i].Shape == shape) { slot = i; break; }
                if (list[i].Rank < list[worst].Rank) worst = i;
            }
            var pick = new Rated(node, rank, shape, powers, ramp, held, price);
            if (slot < 0 && list.Count < width) { list.Add(pick); return; }
            if (slot < 0 && tail && crossed && width > 2)
            {
                // Preserve a defence line and a clock line when their
                // trade-off only becomes visible after the next draw.
                int guard = 0, clockLine = 0;
                for (int i = 1; i < list.Count; ++i)
                {
                    if (Safety(list[i].Shape) > Safety(list[guard].Shape)) guard = i;
                    if (Gap(list[i].Shape) < Gap(list[clockLine].Shape)) clockLine = i;
                }
                worst = -1;
                for (int i = 0; i < list.Count; ++i)
                {
                    if (i == guard && Safety(shape) < Safety(list[i].Shape) ||
                        i == clockLine && Gap(shape) > Gap(list[i].Shape)) continue;
                    if (worst < 0 || list[i].Rank < list[worst].Rank) worst = i;
                }
                bool improvesFrontier = Safety(shape) > Safety(list[guard].Shape) ||
                    Gap(shape) < Gap(list[clockLine].Shape);
                if (!improvesFrontier && rank <= list[worst].Rank) return;
                slot = worst;
                static int Safety(Shape hand) => hand.Hp - hand.Threat;
                static int Gap(Shape hand) => Math.Max(0, hand.Enemy - hand.Pending);
            }
            else
            {
                if (slot < 0) slot = worst;
                if (rank <= list[slot].Rank) return;
            }
            list[slot].Node.Snapshot.ReleaseSimulator();
            list[slot] = pick;
        }
    }
}
