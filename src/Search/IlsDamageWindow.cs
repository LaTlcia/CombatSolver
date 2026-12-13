using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

// Ordering only. Compare actions at the same enemy-side boundary, including
// when one sibling has already resolved that side. No damage crosses a phase.
internal struct IlsDamageWindow
{
    internal int Round;
    internal int Pending;
    internal int Residual;
    internal int ReflectedBuff;
    internal int Setup;

    internal static int Poison(int amount, int extraTriggers, int sides)
    {
        long ticks = Math.Min(amount, (1L + extraTriggers) * sides);
        return TickSum(amount, ticks);
    }

    private static int TickSum(int amount, long ticks)
        => (int)Math.Min(int.MaxValue, ticks * (2L * amount + 1 - ticks) / 2);

    internal static int Gain(SimulationSnapshot before, SimulationSnapshot after)
    {
        var start = before.DamageWindow;
        var end = after.DamageWindow;
        int pending = end.Round == start.Round ? end.Pending : end.Residual;
        return (before.EnemyHp - start.Pending) - (after.EnemyHp - pending);
    }

    // Thorns already contribute raw intent hits to StrategicEffectModel. Replace
    // that term here with per-attacker, HP-capped returns in the damage window.
    internal static int SetupValue(SimulationSnapshot state)
        => state.PersistentBuffValue - state.DamageWindow.ReflectedBuff + state.DamageWindow.Setup;

    internal void Add(SimulatedCombatState combat, SimCreatureState target, int hits, int thorns,
        int accelerant, int poison, int demise, int doom)
    {
        var enemy = target.Creature;
        int hp = target.CurrentHp;
        int asleep = combat.GetAmount<AsleepPower>(enemy);
        // Preserve the setup window until damage actually wakes the target.
        // Applying a stack alone does not consume this tempo.
        if (asleep > 1)
            Setup += Math.Min(hp / 4, 4 * Math.Min(3, asleep - 1));
        if (poison == 0 && doom == 0 && demise == 0 && (hits == 0 || thorns == 0)) return;

        // Current block normally clears before attacks. A stun or a poison
        // wake-up prevents retaliation, even if the old intent had several hits.
        int block = 0;
        if (hits > 0 && thorns > 0)
        {
            if (asleep > 0 && poison > 0) hits = 0;
            block = Math.Max(0, combat.GetAmount<BlockNextTurnPower>(enemy));
            if (combat.GetAmount<BarricadePower>(enemy) > 0) block += target.Block;
        }
        // BeforeSideTurnStart resets the shell's damage counter *before* the
        // first tick. Current player-side hits have already reduced target HP.
        int shell = combat.GetAmount<HardenedShellPower>(enemy);
        int buffer = combat.GetAmount<BufferPower>(enemy);
        int intangible = combat.GetAmount<IntangiblePower>(enemy);
        Pending += Forecast(hp, poison, accelerant, demise, doom, hits, thorns, block, shell, buffer, intangible, 3);
        // T+1's intent was not known at the parent. Do not give EndTurn a free
        // extra attack window or roll the three-side poison horizon forward.
        Residual += Forecast(hp, poison, accelerant, demise, doom, 0, 0, 0, shell, buffer, intangible, 2);
    }

    internal static int Forecast(int hp, int poison, int accelerant, int demise, int doom,
        int hits, int thorns, int block, int shell, int buffer, int intangible, int sides)
    {
        if (doom == 0 && shell == 0 && buffer == 0 && intangible == 0)
            return (int)Math.Min(hp, Poison(poison, accelerant, sides) + (long)demise * sides
                + Math.Max(0, (long)hits * thorns - block));

        int left = hp;
        for (int side = 0; side < sides && left > 0; side++)
        {
            int cap = shell > 0 ? Math.Min(left, shell) : left;
            int ticks = (int)Math.Min(poison, 1L + accelerant);
            int blocked = Math.Min(buffer, ticks);
            buffer -= blocked;
            int loss = intangible > side ? ticks - blocked : TickSum(poison - blocked, ticks - blocked);
            poison -= ticks;
            if (side == 0 && hits > 0 && thorns > 0)
            {
                long unblocked = Math.Max(0, (long)hits * thorns - block);
                long contacts = (unblocked + thorns - 1) / thorns;
                int prevented = (int)Math.Min(contacts, buffer);
                buffer -= prevented;
                loss = (int)Math.Min(cap, loss + (intangible > side
                    ? contacts - prevented : Math.Min(unblocked, (contacts - prevented) * thorns)));
            }
            loss = Math.Min(loss, cap);
            left -= loss;
            if (doom >= left) return hp;
            if (demise > 0 && cap > loss)
            {
                if (buffer > 0) buffer--;
                else left -= Math.Min(cap - loss, intangible > side ? 1 : demise);
            }
        }
        // A sub-threshold Doom stack is progress, never a premature kill.
        return hp - left + (left > 0 ? (int)(Math.Min(left - 1L, doom) * Math.Min(left - 1L, doom) / left) : 0);
    }
}
