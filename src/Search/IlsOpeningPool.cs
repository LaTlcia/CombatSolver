using System.Collections.Immutable;
using System.Numerics;

namespace CombatSolver;

internal enum OpeningFamily { Engine, Guard, Control }

// One producer per request. No nodes, simulation models, writable choice lists
// or lane-owned caches can cross this boundary.
internal sealed class IlsOpeningPool(int producer)
{
    internal const int Capacity = 12;
    internal int Producer { get; } = producer;
    internal sealed record Seed(OpeningFamily Family, ImmutableArray<PlanAction> Actions,
        StateFingerprint State, ContinuationStamp Stamp, int HpLost, int Potions, int Price);

    private Seed[]? _seeds;
    private int _started, _claimed;
    private string _generation = "pending";

    internal bool Begin(int index) => index == Producer && Interlocked.Exchange(ref _started, 1) == 0;

    internal void Publish(Seed[] seeds, int settled, int distinct, int expansions, long ms)
    {
        if (seeds.Length > Capacity) throw new ArgumentOutOfRangeException(nameof(seeds));
        _generation = $"settled={settled},distinct={distinct},seeds={seeds.Length}," +
            $"engine={seeds.Count(s => s.Family == OpeningFamily.Engine)}," +
            $"guard={seeds.Count(s => s.Family == OpeningFamily.Guard)}," +
            $"control={seeds.Count(s => s.Family == OpeningFamily.Control)},expanded={expansions},ms={ms}";
        Volatile.Write(ref _seeds, seeds);
    }

    internal string Summary => Volatile.Read(ref _seeds) == null ? "pending" :
        $"{_generation},dispatched={BitOperations.PopCount((uint)Volatile.Read(ref _claimed))}";

    // The consumer may start before the producer. Never block an ILS lane.
    // Stripe the ranked T2 starts by family and rank. A faster helper cannot
    // take a slower lane's first setup while that lane is completing a walk.
    internal Seed? Take(OpeningFamily preferred, int lane)
    {
        if (Volatile.Read(ref _seeds) is not { } seeds) return null;
        for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < seeds.Length; i++)
            {
                int bit = 1 << i;
                if (Producer > 1 && (i % 3 + i / 3) % Producer != lane % Producer) continue;
                if (pass == 0 && seeds[i].Family != preferred || (Volatile.Read(ref _claimed) & bit) != 0)
                    continue;
                if ((Interlocked.Or(ref _claimed, bit) & bit) == 0) return seeds[i];
            }
        return null;
    }

    internal static ImmutableArray<PlanAction> Freeze(IReadOnlyList<PlanAction> actions)
    {
        static PlanCardChoice Copy(PlanCardChoice choice)
            => choice with { Cards = choice.Cards.ToImmutableArray() };
        return actions.Select(action => action with
        {
            Choice = action.Choice == null ? null : Copy(action.Choice),
            NestedChoices = action.NestedChoices?.Select(Copy).ToImmutableArray(),
            TurnStartChoices = action.TurnStartChoices?.Select(Copy).ToImmutableArray(),
            RelicEffects = null
        }).ToImmutableArray();
    }
}
