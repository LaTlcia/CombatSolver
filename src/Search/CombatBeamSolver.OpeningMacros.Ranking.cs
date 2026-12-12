using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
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
        double accrued = .45 * (now.PersistentBuffValue - (double)baseline.PersistentBuffValue)
            + .20 * (now.LatentSetupValue - (double)baseline.LatentSetupValue);
        return Math.Clamp((projected > 0 ? Math.Max(accrued, .35 * projected) : accrued)
            + .30 * (now.FutureResourceValue - (double)baseline.FutureResourceValue)
            + .65 * (now.RetainedAttackValue - (double)baseline.RetainedAttackValue)
            + .60 * (now.OstyHp - (double)baseline.OstyHp)
            + .55 * (now.DelayedDamageValue - (double)baseline.DelayedDamageValue), -32, 72);
    }

    private readonly record struct OpeningLine(SearchNode Node, ulong Shape = 0, ulong Engines = 0,
        int Powers = 0, float Topdeck = 0, bool Fueled = false, bool Efficient = false,
        bool EngineFirst = false, bool ResourceBoost = false,
        double Engine = 0, double Guard = 0, double Control = 0, OpeningFamily Family = default)
    {
        internal OpeningLine Advance(CombatBeamSolver solver, SearchNode child, SimulationSnapshot root, bool settled)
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
            bool fueled = Fueled || move.Kind == PlanActionKind.UsePotion &&
                (chosen != 0 || now.Energy > before.Energy || now.Stars > before.Stars ||
                 now.HandCount > before.HandCount || now.ZeroCostPlayableCount > before.ZeroCostPlayableCount);
            float top = Math.Max(Topdeck, now.TacticalChoicePrior);

            // A commutative tactic bucket prevents equivalent play orders and
            // interchangeable potion slots from filling every sampling seat.
            StateFingerprintBuilder action = new();
            action.Add(move.CardId);
            action.Add(move.PotionId);
            action.Add(move.TargetCombatId ?? uint.MaxValue);
            if (move.Choice != null)
                foreach (var token in move.Choice.Cards) action.Add(token.CardId);
            ulong key = action.Finish().First;
            ulong engines = power ? unchecked(Engines + key) : Engines;
            ulong shape = unchecked(Shape + key);
            if (settled)
            {
                // Cluster by the resulting engine and hand economy at T2.
                // Distinct action sets are not necessarily different starts.
                StateFingerprintBuilder board = new();
                board.Add(engines);
                board.Add(now.HandCount);
                board.Add(now.Energy);
                board.Add(now.Stars);
                board.Add(now.RetainedAttackValue / 10);
                board.Add(now.PersistentBuffValue / 10);
                board.Add(now.AliveEnemyMask);
                shape = board.Finish().First;
            }

            int loss = root.PlayerHp - now.PlayerHp;
            int price = now.PotionStrategicCost - root.PotionStrategicCost;
            int threat = Math.Max(0, now.PlayerHp - now.ProjectedPlayerHp);
            int atRisk = settled ? loss : loss + threat;
            double damage = root.EnemyHp - now.EnemyHp;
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
            // Use the actual T2 draw and settled powers, never a projected end-turn hand.
            double hint = settled ? CombatValueGuidance.RankOpening(child) : now.ActionPrior;
            engine += hint;
            guard += hint;
            trade += hint;
            bool efficient = powers >= 2 && extra == 0 && atRisk <= Math.Max(1, root.PlayerMaxHp / 12);
            return new(child, shape, engines, powers, top, fueled, efficient, early, boost, engine, guard, trade);
        }

        private static double HandSetup(CombatBeamSolver solver, SimulationSnapshot now, bool settled, int chosen)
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
        private static double FocusGain(SimulationSnapshot root, SimulationSnapshot now)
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

    private static List<OpeningLine> SelectOpeningLines(List<OpeningLine> candidates, int width)
    {
        // Reserve a representative of each family before adding cheaper,
        // potion-enabled and alternative tactical orders. Relax the diversity
        // preference when a small hand cannot supply twelve distinct shapes.
        var leaders = new List<OpeningLine>(width);
        Span<StateFingerprint> states = stackalloc StateFingerprint[width];
        Span<ulong> shapes = stackalloc ulong[width];
        for (int slot = 0; slot < width && slot < candidates.Count; slot++)
        {
            var family = (OpeningFamily)(slot % 3);
            int best = -1, admitted = -1;
            double score = double.NegativeInfinity;
            for (int i = 0; i < candidates.Count; i++)
            {
                var line = candidates[i];
                if (states[..slot].Contains(line.Node.StateKey)) continue;
                int priority = shapes[..slot].Contains(line.Shape) ? 0 : 1;
                bool preserve = slot switch
                {
                    // Keep one engine that acts before any generator spends its
                    // triggers. A second seat protects real resource enablers.
                    0 => line.Efficient || line.EngineFirst && line.Node.PotionCount <= 1,
                    6 => line.ResourceBoost && line.Node.PotionCount == 1,
                    3 or 4 or 5 => line.Node.PotionCount == 0,
                    7 or 8 => line.Fueled && line.Node.PotionCount == 1,
                    _ => false,
                };
                if (preserve) priority += 2;
                double rank = family switch
                {
                    OpeningFamily.Guard => line.Guard,
                    OpeningFamily.Control => line.Control,
                    _ => line.Engine
                };
                if (priority > admitted || priority == admitted && rank > score)
                    (best, admitted, score) = (i, priority, rank);
            }
            if (best < 0) break;
            var selected = candidates[best];
            leaders.Add(selected with { Family = family });
            states[slot] = selected.Node.StateKey;
            shapes[slot] = selected.Shape;
        }
        return leaders;
    }
}
