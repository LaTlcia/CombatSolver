using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed class TeamRolloutPolicy
{
    // The first evaluated end for a parent supplies a legal example of the entire
    // enemy phase, including redirected hits and each ally's existing protection.
    // Other end choices can differ; this example is used only to order actions.
    private readonly record struct SwallowRisk(int Turns, int HpAtRisk);
    private sealed record EndCost(int[] Incoming, SwallowRisk[]? Pits, double Horizon);

    private static int SandpitTurns(TeamNativePotionBranch branch, Creature seat)
    {
        var combat = (SimulatedCombatState)branch.Simulator.State.CombatState;
        int turns = int.MaxValue;
        foreach (var power in combat.EffectivePowers())
            if (power is SandpitPower && power.Target == seat && power.Amount > 0 &&
                combat.ContainsCreature(power.Owner) && branch.Simulator.State.GetCreature(power.Owner).IsAlive)
                turns = Math.Min(turns, power.Amount);
        return turns;
    }

    private static double SwallowPressure(int turns, int hpAtRisk) => turns switch
    {
        int.MaxValue => 0,
        1 => 100 + hpAtRisk,
        _ => 12d / turns,
    };
    private readonly ConditionalWeakTable<TeamNativePotionBranch, EndCost> _endCosts = new();

    internal void ObserveEnd(TeamNativePotionBranch parent, TeamNativePotionBranch afterEnd)
    {
        if (_endCosts.TryGetValue(parent, out _)) return;
        var before = (SimulatedCombatState)parent.Simulator.State.CombatState;
        var after = (SimulatedCombatState)afterEnd.Simulator.State.CombatState;
        int[] loss = new int[before.Players.Count];
        SwallowRisk[]? pits = null;
        bool hasSandpit = before.EffectivePowers().Any(static p => p is SandpitPower);
        for (int i = 0; i < loss.Length; i++)
        {
            var seat = before.Players[i].Creature;
            loss[i] = after.IncomingAttack(seat) - before.IncomingAttack(seat);
            if (hasSandpit && SandpitTurns(parent, seat) is < int.MaxValue and var turns)
            {
                int directLoss = after.GetDirectKillHpLost(seat) - before.GetDirectKillHpLost(seat);
                (pits ??= new SwallowRisk[loss.Length])[i] =
                    new(turns, directLoss > 0 ? directLoss : parent.Simulator.State.GetCreature(seat).CurrentHp);
            }
        }
        double horizon = Math.Clamp(parent.EffectiveEnemyHp / (25d * loss.Length), 1, 5);
        _endCosts.Add(parent, new(loss, pits, horizon));
    }

    internal readonly record struct Seat(int Hp, int Block, int Threat);

    internal float Pressure(TeamNativePotionBranch parent, TeamNativePotionBranch child, int progress, bool vectorize)
    {
        _endCosts.TryGetValue(parent, out var end);
        var after = child.Simulator.State;
        var players = after.CombatState.Players;
        Span<Seat> seats = stackalloc Seat[players.Count];
        int count = 0;
        for (int i = 0; i < players.Count; i++)
        {
            var actor = after.GetCreature(players[i].Creature);
            if (actor.IsAlive) seats[count++] = new(actor.CurrentHp, actor.Block, end?.Incoming[i] ?? 0);
        }
        return Pressure(seats[..count], progress, vectorize);
    }

    // Minimize inside each scenario. Switching the weakest seat at 1x cannot lower the other margins.
    internal static float Pressure(ReadOnlySpan<Seat> seats, int progress, bool vectorize)
    {
        if (seats.IsEmpty) return 0;
        float sum = Math.Clamp(progress, -64, 64);
        if (vectorize && Vector128.IsHardwareAccelerated)
        {
            var scale = Vector128.Create(.25f, .5f, .75f, 1f);
            var cap = Vector128.Create(32f);
            for (int half = 0; half < 2; half++)
            {
                var margin = cap;
                foreach (var seat in seats)
                {
                    var loss = Vector128.Max(Vector128<float>.Zero, scale * seat.Threat - Vector128.Create((float)seat.Block));
                    margin = Vector128.Min(margin, Vector128.Create((float)seat.Hp) - loss);
                }
                sum += Vector128.Sum(Vector128.Max(-cap, margin));
                scale += Vector128.Create(1f);
            }
        }
        else
        {
            for (int k = 1; k <= 8; k++)
            {
                float margin = 32f;
                foreach (var seat in seats)
                    margin = Math.Min(margin, seat.Hp - Math.Max(0f, seat.Threat * (k * .25f) - seat.Block));
                sum += Math.Max(-32f, margin);
            }
        }
        return sum / 1024f;
    }

    internal double Score(TeamNativePotionBranch parent, TeamNativePotionBranch child,
        TeamAction[] actions, int style, double baseScore, IlsRole role = IlsRole.Primary)
        => Score(parent, child, actions, style, baseScore, role, out _);

    internal double Score(TeamNativePotionBranch parent, TeamNativePotionBranch child,
        TeamAction[] actions, int style, double baseScore, IlsRole role, out bool idlePotion)
    {
        idlePotion = false;
        if (actions.Length != 1 || actions[0].Kind == "End" || child.LastActionAdvancedPhase
            || child.Simulator.TerminalStamp.HasValue) return baseScore;
        var action = actions[0];
        var before = parent.Simulator.State;
        var after = child.Simulator.State;
        var combat = (SimulatedCombatState)before.CombatState;
        var nextCombat = (SimulatedCombatState)after.CombatState;
        _endCosts.TryGetValue(parent, out var end);
        double horizon = end?.Horizon ?? 3;
        double setupWeight = style switch { 0 => 1.1, 1 => .65, _ => 1.6 };
        double score = baseScore;
        for (int i = 0; i < combat.Players.Count; i++)
        {
            var player = combat.Players[i];
            var seat = player.Creature;
            var previous = before.GetCreature(seat);
            if (previous.IsDead) continue;
            var next = after.GetCreature(seat);
            if (end != null)
            {
                int incoming = Math.Max(0, end.Incoming[i] - previous.Block);
                if (next.IsAlive && end.Pits?[i] is { Turns: > 0 } pit)
                {
                    double avoided = SwallowPressure(pit.Turns, pit.HpAtRisk)
                        - SwallowPressure(SandpitTurns(child, seat), pit.HpAtRisk);
                    score += role == IlsRole.Rescue ? 2 * avoided : avoided;
                }
                int gainedBlock = next.Block - previous.Block;
                // Remove the old flat credit for surplus block and prefer saving
                // a player who would otherwise die during the observed end phase.
                double baseBlockCredit = (Math.Min(next.Block, 24) - Math.Min(previous.Block, 24))
                    * (next.CurrentHp <= 12 ? 2 : 1) * (style == 0 ? 1.5 : .7);
                double needed = Math.Min(Math.Max(0, gainedBlock), incoming);
                double urgency = incoming >= previous.CurrentHp ? 6 :
                    incoming * 2 >= previous.CurrentHp ? 3.5 : 2;
                if (role == IlsRole.Rescue && incoming * 2 >= previous.CurrentHp) urgency *= 1.75;
                score += needed * urgency - baseBlockCredit;
            }
            score += Math.Max(0, next.CurrentHp - previous.CurrentHp) * (previous.CurrentHp < 15 ? 3 : 1.3);
            var oldResources = before.GetPlayerCombatState(player);
            var resources = after.GetPlayerCombatState(player);
            bool played = player.NetId == action.ActorId && action.Kind == "Card";
            int cardsAdded = resources.Hand.Cards.Count - oldResources.Hand.Cards.Count + (played ? 1 : 0);
            score += Math.Min(Math.Max(0, cardsAdded), 4) * (resources.Energy > 0 ? 3.5 : 1);
            score += Math.Max(0, resources.Energy - oldResources.Energy) * Math.Min(7, 2 * resources.Hand.Cards.Count);
            score += Math.Min(4, Math.Max(0, resources.Stars - oldResources.Stars));
            if (played && action.Slot is { } slot && oldResources.Hand.Cards[slot].Preview.Type == CardType.Power)
                score += setupWeight * horizon * 2.8;
            int strength = nextCombat.GetAmount<StrengthPower>(seat) - combat.GetAmount<StrengthPower>(seat);
            int dexterity = nextCombat.GetAmount<DexterityPower>(seat) - combat.GetAmount<DexterityPower>(seat);
            int expiryAttack = 0, expiryBlock = 0;
            if (strength > 0 || dexterity > 0)
            {
                var prior = TemporaryStats(combat, seat);
                var now = TemporaryStats(nextCombat, seat);
                expiryAttack = Math.Clamp(now.Attack - prior.Attack, 0, Math.Max(0, strength));
                expiryBlock = Math.Clamp(now.Block - prior.Block, 0, Math.Max(0, dexterity));
            }
            score += setupWeight * horizon * ((strength - expiryAttack) * 1.4 + dexterity - expiryBlock);
            if (expiryAttack == 0 && expiryBlock == 0) continue;

            // Consume the recipient's shared energy, stars, free plays and
            // immediately reachable draws only once per temporary stat.
            int payoff = 0;
            if (child.CanAct(player))
            {
                bool bound = nextCombat.ReadValueEngine(child.Simulator, seat).BoundSpent;
                if (expiryAttack > 0)
                    payoff += CombatValueFeatures.Window(child.Simulator, player, resources.Energy,
                        resources.Stars, child.EffectiveEnemyHp, bound, strengthBonus: expiryAttack, strengthApplied: true);
                if (expiryBlock > 0)
                    payoff += CombatValueFeatures.Window(child.Simulator, player, resources.Energy, resources.Stars,
                        end == null ? next.CurrentHp : end.Incoming[i] - next.Block, bound, dexterityBonus: expiryBlock);
            }
            score += payoff;
            if (action.Kind == "Potion" && payoff == 0 && strength == expiryAttack && dexterity == expiryBlock)
                idlePotion = true;
        }
        foreach (var enemy in combat.Enemies)
        {
            var previousEnemy = before.GetCreature(enemy);
            if (previousEnemy.IsDead) continue;
            var nextEnemy = after.GetCreature(enemy);
            if (nextEnemy.IsDead)
            {
                int remaining = nextCombat.EffectiveEnemyHp(enemy, nextEnemy);
                if (remaining > 0)
                {
                    // Incapacitating a living enemy can temporarily increase the simulator's
                    // remaining-HP estimate when it gains a future revival. Value the immediate
                    // hit and the missed enemy action only for local action ordering.
                    int correction = Math.Max(0, previousEnemy.CurrentHp + remaining -
                        combat.EffectiveEnemyHp(enemy, previousEnemy));
                    int attacks = combat.CurrentAttacks(enemy).HitCount;
                    score += correction * (style == 1 ? 2 : 1) + 8 + Math.Min(attacks, 3) * 4;
                }
                continue;
            }
            // A newly vulnerable enemy benefits attacks from every still-active
            // seat. Additional stacks mainly matter in future rounds.
            var oldVulnerable = combat.GetAmount<VulnerablePower>(enemy);
            var newVulnerable = nextCombat.GetAmount<VulnerablePower>(enemy);
            if (newVulnerable > oldVulnerable)
                score += oldVulnerable == 0 ? 3.5 * combat.Players.Count : 1;
            if (combat.GetAmount<WeakPower>(enemy) == 0 && nextCombat.GetAmount<WeakPower>(enemy) > 0)
                score += end == null ? 3 : .25 * end.Incoming.Sum();
        }
        // Mixed potions or real on-use triggers may be valuable on their own.
        idlePotion &= score == baseScore && parent.EffectiveEnemyHp == child.EffectiveEnemyHp;
        return score;
    }

    private static (int Attack, int Block) TemporaryStats(SimulatedCombatState combat, Creature owner)
    {
        int attack = 0, block = 0;
        foreach (var power in combat.EffectivePowers())
        {
            if (power is not (TemporaryStrengthPower or TemporaryDexterityPower) ||
                power.Owner != owner || power.Amount <= 0 || power.TypeForCurrentAmount != PowerType.Buff) continue;
            if (power is TemporaryStrengthPower) attack += power.Amount;
            else block += power.Amount;
        }
        return (attack, block);
    }
}
