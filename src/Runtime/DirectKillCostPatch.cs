using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using STS2RitsuLib.Patching.Models;

namespace CombatSolver;

// KillWithoutCheckingWinCondition removes the remaining HP before its first await.
// Observe that synchronous HP change even if a subsequent death save heals the player.
internal sealed class DirectKillCostPatch : IPatchMethod
{
    private sealed class Counter { public int Total; }
    private static readonly ConditionalWeakTable<Creature, Counter> Totals = new();
    public static string PatchId => "combat_solver_direct_kill_cost";
    public static string Description => "记录原生直接击杀实际扣除的玩家生命";
    public static ModPatchTarget[] GetTargets() =>
        [new(typeof(CreatureCmd), "KillWithoutCheckingWinCondition", [typeof(Creature), typeof(CardModel), typeof(bool), typeof(int)])];

    internal static int Read(Creature? creature) =>
        creature != null && Totals.TryGetValue(creature, out var counter) ? counter.Total : 0;

    public static void Prefix(Creature creature, out Action<int, int>? __state)
    {
        __state = null;
        if (!creature.IsPlayer || creature.CurrentHp <= 0) return;
        bool observed = false;
        __state = (before, after) =>
        {
            if (observed || before <= 0 || after != 0) return;
            observed = true;
            Totals.GetOrCreateValue(creature).Total += before;
        };
        creature.CurrentHpChanged += __state;
    }

    public static void Finalizer(Creature creature, Action<int, int>? __state)
    {
        if (__state != null) creature.CurrentHpChanged -= __state;
    }
}
