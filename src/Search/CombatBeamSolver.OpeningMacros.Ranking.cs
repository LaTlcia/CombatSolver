using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    // This is a lane-local hint, never a routing key. Pick a scarce recurring
    // payoff from the three live piles once, not from the permanent deck.
    private readonly record struct OpeningTactics(string? Payload, int Asleep, bool Extended, bool Pressure)
    {
        internal static OpeningTactics Capture(CombatBeamSolver solver, SimulationSnapshot root)
        {
            var state = root.Simulator.State;
            var player = state.GetPlayerCombatState(solver._player);
            var candidates = new Dictionary<string, (int Copies, double Value)>();
            int flow = 0;
            bool delayed = root.DelayedDamageValue > 0;
            foreach (var pile in new[] { player.Hand, player.DrawPile, player.DiscardPile })
                for (int i = 0; i < pile.Cards.Count; ++i)
                {
                    var card = pile.Cards[i].Preview;
                    var vars = card.DynamicVars;
                    double draws = CardChoiceSupport.DynamicVarBaseValue(vars, "Cards");
                    if (draws > 0) flow += Math.Min(4, (int)draws);
                    bool recurring = CardChoiceSupport.DynamicVarBaseValue(vars, nameof(PoisonPower)) > 0 ||
                        CardChoiceSupport.DynamicVarBaseValue(vars, nameof(DoomPower)) > 0 ||
                        CardChoiceSupport.DynamicVarBaseValue(vars, "Demise") > 0;
                    delayed |= recurring;
                    if (card.Type == CardType.Power) continue;
                    var current = candidates.GetValueOrDefault(card.Id.Entry);
                    double value = CardChoiceSupport.DiscardLoss(card) + (recurring ? 24 : 0);
                    candidates[card.Id.Entry] = (current.Copies + 1, Math.Max(value, current.Value));
                }
            string? payload = null;
            double best = 0;
            foreach (var (id, candidate) in candidates)
                if (candidate.Value > best * candidate.Copies)
                    (best, payload) = (candidate.Value / candidate.Copies, id);
            int asleep = Sleep(root);
            bool extended = delayed || asleep > 0 || root.RevivingEnemyCount != 0 || root.EnemyHp > root.RawEnemyHp
                || root.SandpitRemaining > 0 || flow >= Math.Max(5, root.LiveDeckSize / 2);
            bool pressure = RequiresPressureProbe(root);
            return new(payload, asleep, extended || pressure, pressure);
        }

        // A conversion engine alone says nothing about the incoming attack.
        // Use the captured threshold even if its Power is applied next turn.
        internal static bool RequiresPressureProbe(SimulationSnapshot root)
        {
            if (root.ProjectedPlayerHp <= 0) return true;
            var combat = (SimulatedCombatState)root.Simulator.State.CombatState;
            foreach (var enemy in combat.Enemies)
                if (combat.HasPendingBreakThreshold(enemy) || combat.GetAmount<PlowPower>(enemy) > 0 ||
                    combat.GetAmount<ShriekPower>(enemy) > 0) return true;
            return false;
        }

        internal static int Sleep(SimulationSnapshot snapshot)
        {
            var combat = (SimulatedCombatState)snapshot.Simulator.State.CombatState;
            int remaining = 0;
            for (int i = 0; i < combat.Enemies.Count; i++)
            {
                var enemy = combat.Enemies[i];
                remaining = Math.Max(remaining, Math.Max(combat.GetAmount<AsleepPower>(enemy),
                    combat.GetAmount<SlumberPower>(enemy)));
            }
            return remaining;
        }

        // Card pile index zero is the next draw. A payoff in discard has to
        // survive a reshuffle; never assume that the shuffle puts it on top.
        internal double Access(CombatBeamSolver solver, SimulationSnapshot snapshot, out double progress)
        {
            progress = 0;
            if (Payload == null || !snapshot.HasSimulator) return 0;
            var state = snapshot.Simulator.State.GetPlayerCombatState(solver._player);
            var hand = state.Hand.Cards;
            var draw = state.DrawPile.Cards;
            var discard = state.DiscardPile.Cards;
            progress = 1 - Math.Min(1, (double)draw.Count / Math.Max(1, snapshot.LiveDeckSize));
            for (int i = 0; i < hand.Count; i++)
                if (hand[i].Preview.Id.Entry == Payload)
                    return ((SimulatedCombatState)snapshot.Simulator.State.CombatState)
                        .CanPlayCard(snapshot.Simulator, hand[i]) ? 26 : 10;
            for (int i = 0; i < draw.Count; i++)
                if (draw[i].Preview.Id.Entry == Payload) return 22d / (1 + .25 * i);
            for (int i = 0; i < discard.Count; i++)
                if (discard[i].Preview.Id.Entry == Payload)
                    return 20d / (1 + .25 * (draw.Count + (discard.Count - 1) * .5));
            return 0;
        }
    }

    // The active Power projection (including per-character opening commitments)
    // overlaps the snapshot's persistent buffs. Use the stronger signal once.
    // A projected return can guide a repair but never changes a victory cost.
    private static double IlsGrowthPotential(SearchNode child, SimulationSnapshot baseline)
    {
        var now = child.Snapshot;
        int projected = child.PowerCommitment?.ProvisionalPotential ?? 0;
        if (projected > 0)
            for (var prior = child.Parent; prior != null; prior = prior.Parent)
                if (prior.StateKey == baseline.StateKey)
                {
                    projected -= prior.PowerCommitment?.ProvisionalPotential ?? 0;
                    break;
                }
        double accrued = .45 * (IlsDamageWindow.SetupValue(now) - (double)IlsDamageWindow.SetupValue(baseline))
            + .20 * (now.LatentSetupValue - (double)baseline.LatentSetupValue);
        return Math.Clamp((projected > 0 ? Math.Max(accrued, .35 * projected) : accrued)
            + .30 * (now.FutureResourceValue - (double)baseline.FutureResourceValue)
            + .65 * (now.RetainedAttackValue - (double)baseline.RetainedAttackValue)
            + .60 * (now.OstyHp - (double)baseline.OstyHp), -32, 72);
    }

    private readonly record struct OpeningLine(SearchNode Node, ulong Shape = 0, ulong Engines = 0,
        int Powers = 0, float Topdeck = 0, bool Fueled = false, bool Efficient = false,
        bool EngineFirst = false, bool ResourceBoost = false,
        double Engine = 0, double Guard = 0, double Tempo = 0, double Cycle = 0,
        int Casts = 0, int Asleep = 0, bool Woke = false, OpeningFamily Family = default,
        ulong Origin = 0, ulong FirstMove = 0, bool PayloadFirst = false)
    {
        internal OpeningLine Advance(CombatBeamSolver solver, SearchNode child, SimulationSnapshot root, bool settled,
            OpeningTactics tactics)
        {
            var before = Node.Snapshot;
            var now = child.Snapshot;
            var move = child.Action!;
            bool power = move.Kind == PlanActionKind.PlayCard && PowerCardIds.Value.Contains(move.CardId);
            int powers = Math.Max(Powers + (power ? 1 : 0), child.PowerCommitment?.PowerCardsPlayed ?? 0);
            int chosen = CountChosenPowers(move);
            bool early = EngineFirst || power && Node.ActionCount == 0;
            bool boost = ResourceBoost || move.Kind == PlanActionKind.UsePotion &&
                (now.Energy > before.Energy || now.Stars > before.Stars || now.HandCount - before.HandCount > 1);
            bool fueled = Fueled || now.PotionEnablesFollowUp || move.Kind == PlanActionKind.UsePotion &&
                (chosen != 0 || now.Energy > before.Energy || now.Stars > before.Stars ||
                 now.HandCount > before.HandCount || now.ZeroCostPlayableCount > before.ZeroCostPlayableCount);
            float top = Math.Max(Topdeck, now.TacticalChoicePrior);
            int casts = Casts + (move.Kind == PlanActionKind.PlayCard && move.CardId == tactics.Payload ? 1 : 0);
            int asleep = tactics.Asleep == 0 || !now.HasSimulator ? 0 : OpeningTactics.Sleep(now);
            bool woke = Woke || Asleep > (settled ? 1 : 0) && asleep == 0;
            double access = tactics.Access(solver, now, out double progress);

            // A commutative tactic bucket prevents equivalent play orders and
            // interchangeable potion slots from filling every sampling seat.
            StateFingerprintBuilder action = new();
            action.Add(move.CardId);
            action.Add(move.PotionId);
            action.Add(move.TargetCombatId ?? uint.MaxValue);
            ulong first = FirstMove == 0 ? action.Finish().First : FirstMove;
            bool lead = PayloadFirst || FirstMove == 0 && move.Kind == PlanActionKind.PlayCard &&
                move.CardId == tactics.Payload;
            if (move.Choice != null)
                foreach (var token in move.Choice.Cards) action.Add(token.CardId);
            ulong key = action.Finish().First;
            ulong engines = power ? unchecked(Engines + key) : Engines;
            ulong shape = unchecked(Shape + key);
            if (settled)
            {
                // Cluster by the resulting engine and hand economy at turn start.
                // Distinct action sets are not necessarily different starts.
                StateFingerprintBuilder board = new();
                board.Add(engines);
                board.Add(now.HandCount);
                board.Add(now.Energy);
                board.Add(now.Stars);
                board.Add(now.RetainedAttackValue / 10);
                board.Add(now.PersistentBuffValue / 10);
                board.Add(now.AliveEnemyMask);
                if (tactics.Extended)
                {
                    board.Add(now.DamageWindow.Pending);
                    board.Add(casts);
                    board.Add(asleep);
                    board.Add(now.ShufflesCrossed);
                    board.Add((int)access / 4);
                }
                shape = board.Finish().First;
            }

            int loss = root.PlayerHp - now.PlayerHp;
            int price = now.PotionStrategicCost - root.PotionStrategicCost;
            // A raw potion ledger omits the end-of-act exchange rate and
            // replacement credit. Keep the ledger on receipts unchanged.
            if (tactics.Extended && price > 0 && solver._potionPolicy == SolverPotionPolicy.Smart)
                price = solver.VictoryValue(child).PotionPrice;
            int threat = Math.Max(0, now.PlayerHp - now.ProjectedPlayerHp);
            int atRisk = settled ? loss : loss + threat;
            double damage = now.Turn <= root.Turn + 1 ? IlsDamageWindow.Gain(root, now)
                : root.EnemyHp - now.EnemyHp + now.DamageWindow.Pending - root.DamageWindow.Pending;
            double initiative = 8 * (root.AliveEnemyCount - now.AliveEnemyCount)
                + 2 * now.EnemyWeakTurns + 3 * now.EnemyVulnerableTurns
                + 2 * now.EnemyStrengthSuppression;
            // At T2 use actual resources, not hypothetical T1 energy or draw.
            // The control family prices a small loss by the *resulting* draw,
            // without awarding any points for taking damage per se.
            double resources = (settled ? 8 : 4) * Math.Min(now.Energy, 8)
                + 2 * Math.Min(8, now.Stars) + (settled ? 4 : 2) * now.HandCount
                + 2 * now.ZeroCostPlayableCount + .25 * Math.Clamp(now.ReachableHandValue, 0, 60);
            double growth = IlsGrowthPotential(child, root) + powers * 21 + HandSetup(solver, now, settled, chosen);
            double control = settled ? 0 : top;
            double danger = now.ProjectedPlayerHp <= 0 ? 35 : settled ? threat * .33 : 0;
            // Preserve one fuel action through its payoff, while charging the
            // marginal cost of chaining unrelated damage potions on top.
            int extra = Math.Max(0, now.PotionUseCount - root.PotionUseCount - 1);
            double engine = growth + resources + .28 * damage + .35 * control
                - 1.6 * atRisk - danger - (settled ? .95 : .42) * price - 15 * extra;
            double guard = .42 * growth + .42 * resources + .65 * damage + initiative
                - 4 * atRisk - danger - price - 12 * extra + (atRisk <= 0 ? 35 : 0);
            double trade = .6 * growth + 1.15 * resources + .85 * damage + initiative + control
                + FocusGain(root, now) - 1.5 * atRisk - danger - price - 10 * extra;
            int pending = Math.Min(now.EnemyHp, now.DamageWindow.Pending);
            if (tactics.Extended)
            {
                engine += .80 * pending + .45 * Math.Max(0, pending - before.DamageWindow.Pending);
                trade += .45 * Math.Max(0, root.EnemyHp - now.EnemyHp) + (woke ? 8 : 0);
                guard += 3 * asleep - (settled ? .4 * threat : 0);
            }
            // Reward an actual redraw more than approaching the next shuffle.
            // A cycle without a payoff earns no accumulating shuffle bonus.
            double cycle = 38 * casts + 1.3 * access + .35 * resources + .5 * damage
                + .3 * growth + 10 * (progress + Math.Min(casts, now.ShufflesCrossed))
                - 2 * atRisk - danger - price - 10 * extra;
            // Use the actual T2 draw and settled powers, never a projected end-turn hand.
            double hint = settled ? CombatValueGuidance.RankOpening(child)
                : now.ActionPrior + (tactics.Extended ? Math.Min(0, now.TacticalChoicePrior) : 0);
            if (tactics.Extended && settled && Node.Parent?.Turn != Node.Turn &&
                before.Energy > 0 && before.HandCount > 0 && Asleep == 0)
                hint -= 18;
            engine += hint;
            guard += hint;
            trade += hint;
            bool efficient = powers >= 2 && extra == 0 && atRisk <= Math.Max(1, root.PlayerMaxHp / 12);
            return new(child, shape, engines, powers, top, fueled, efficient, early, boost,
                engine, guard, trade, cycle + hint, casts, asleep, woke, Origin: Origin,
                FirstMove: first, PayloadFirst: lead);
        }

        internal static double HandSetup(CombatBeamSolver solver, SimulationSnapshot now, bool settled, int chosen)
        {
            // Include generated and drawn cards even when they were not picked
            // through a choice. Only value a draft while it is actually in hand.
            if (!now.HasSimulator) return Math.Min(2, chosen) * 8;
            var sim = now.Simulator;
            var cards = sim.State.GetPlayerCombatState(solver._player).Hand.Cards;
            var combat = (SimulatedCombatState)sim.State.CombatState;
            double value = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                bool power = card.Preview.Type == CardType.Power;
                if (power)
                {
                    value += combat.CanPlayCard(sim, card) ? 11 : 3;
                    continue;
                }
                if (!settled) continue;
                var variables = card.Preview.DynamicVars;
                double access = CardChoiceSupport.DynamicVarBaseValue(variables, "Cards")
                    + CardChoiceSupport.DynamicVarBaseValue(variables, "Energy")
                    + .5 * CardChoiceSupport.DynamicVarBaseValue(variables, "Stars");
                if (access > 0 && combat.CanPlayCard(sim, card)) value += Math.Min(8, access * 3);
            }
            return Math.Min(32, value);
        }

        // Compare damage as a fraction of each victim's initial durability.
        // The same hit matters more on the smaller threat in a multi-target fight.
        internal static double FocusGain(SimulationSnapshot root, SimulationSnapshot now)
        {
            if (root.AliveEnemyCount < 2) return 0;
            var initial = root.EnemyDurabilityByCombatId;
            var current = now.EnemyDurabilityByCombatId;
            double best = 0;
            for (int i = 0; i < initial.Count; i++)
            {
                var target = initial[i];
                for (int j = 0; j < current.Count; j++)
                    if (current[j].CombatId == target.CombatId)
                    {
                        best = Math.Max(best, 60d * (target.Durability - current[j].Durability)
                            / Math.Max(1, target.Durability));
                        break;
                    }
            }
            return best;
        }
    }

    private static List<OpeningLine> SelectOpeningLines(List<OpeningLine> candidates, int width, bool extended,
        List<OpeningLine>? buffer = null)
    {
        // Reserve a representative of each family before adding cheaper,
        // potion-enabled and alternative tactical orders. Relax the diversity
        // preference when a small hand cannot supply twelve distinct shapes.
        var leaders = buffer ?? new List<OpeningLine>(width);
        leaders.Clear();
        Span<StateFingerprint> states = stackalloc StateFingerprint[width];
        Span<ulong> shapes = stackalloc ulong[width];
        Span<ulong> origins = stackalloc ulong[width];
        Span<ulong> firstMoves = stackalloc ulong[width];
        for (int slot = 0; slot < width && slot < candidates.Count; slot++)
        {
            // Three seats leave room for only one of Tempo and Cycle.
            // Carry the Cycle preference along with its usual payload guard.
            int seat = extended && width == 3 && slot == 2 ? 3 : slot;
            var family = extended ? (OpeningFamily)(seat % 4)
                : width == IlsOpeningPool.Capacity && slot >= 3 && slot == Math.Min(width, candidates.Count) - 1
                    ? OpeningFamily.Cycle : (OpeningFamily)(slot % 3);
            int best = -1, admitted = -1;
            double score = double.NegativeInfinity;
            for (int i = 0; i < candidates.Count; i++)
            {
                var line = candidates[i];
                if (states[..slot].Contains(line.Node.StateKey)) continue;
                int priority = shapes[..slot].Contains(line.Shape) ? 0 : 1;
                bool preserve = extended ? seat switch
                {
                    0 => line.Efficient || line.EngineFirst && line.Node.PotionCount <= 1,
                    1 => line.Asleep > 0,
                    2 => line.Woke,
                    3 => line.PayloadFirst && line.Node.PotionCount == 0,
                    4 or 5 or 6 or 7 => line.Node.PotionCount == 0,
                    8 => line.ResourceBoost && line.Node.PotionCount == 1,
                    _ => false,
                } : slot switch
                {
                    // Keep one engine that acts before any generator spends its
                    // triggers. A second seat protects real resource enablers.
                    0 => line.Efficient || line.EngineFirst && line.Node.PotionCount <= 1,
                    6 => line.ResourceBoost && line.Node.PotionCount == 1,
                    3 or 4 or 5 => line.Node.PotionCount == 0,
                    7 or 8 => line.Fueled && line.Node.PotionCount == 1,
                    _ => false,
                };
                double rank = family switch
                {
                    OpeningFamily.Guard => line.Guard,
                    OpeningFamily.Tempo => line.Tempo,
                    OpeningFamily.Cycle => line.Cycle,
                    _ => line.Engine
                };
                if (extended)
                {
                    // Soft variety within an equal-cost tranche. Do not let a
                    // novel play order outrank a full turn of avoided damage.
                    rank += 9 * priority;
                    if (line.Origin != 0)
                        rank -= 14 * origins[..slot].Count(line.Origin);
                    priority = slot < 8 && line.Node.PotionCount == 0 ? 2 : 0;
                    if (preserve) priority++;
                }
                else if (preserve) priority += 2;
                // The same opener can produce many different discards. Give
                // a second starting order room to demonstrate its payoff.
                if (extended && slot >= 2 && !firstMoves[..slot].Contains(line.FirstMove) &&
                    line.Node.Action?.Kind != PlanActionKind.EndTurn) rank += 22;
                if (extended && slot >= 4) rank -= 6 * firstMoves[..slot].Count(line.FirstMove);
                if (priority > admitted || priority == admitted && rank > score)
                    (best, admitted, score) = (i, priority, rank);
            }
            if (best < 0) break;
            var selected = candidates[best];
            leaders.Add(selected with { Family = family });
            states[slot] = selected.Node.StateKey;
            shapes[slot] = selected.Shape;
            origins[slot] = selected.Origin;
            firstMoves[slot] = selected.FirstMove;
        }
        return leaders;
    }
}
