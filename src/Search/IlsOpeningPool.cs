using System.Collections.Immutable;
using System.Numerics;

namespace CombatSolver;

internal enum OpeningFamily { Engine, Guard, Tempo, Cycle }

// One producer per request. No nodes, simulation models, writable choice lists
// or lane-owned caches can cross this boundary.
internal sealed class IlsOpeningPool(int producer, bool privateSetup = false)
{
    internal const int Capacity = 12;
    internal const int LastTurn = 5;
    internal int Producer { get; } = producer;
    // A Start receipt belongs to exactly one settled choice. No other lane
    // is allowed to consume it, so its owner must have access to every slot.
    internal bool PrivateSetup { get; } = privateSetup;
    internal sealed record Seed(OpeningFamily Family, ImmutableArray<PlanAction> Actions,
        StateFingerprint State, ContinuationStamp Stamp, int HpLost, int Potions, int Price)
    {
        public bool Conversion { get; init; }
        internal int Variety { get; } = Actions.IsDefault ? 0 : Actions
            .Where(a => a is { Kind: PlanActionKind.PlayCard }).Select(a => a.CardId).Distinct().Count();
    }

    private sealed class Layer(Seed[] seeds, string summary)
    {
        internal readonly Seed[] Seeds = seeds;
        internal readonly string Summary = summary;
        internal int Claimed;
        internal int Restarted;
    }

    private readonly Layer?[] _layers = new Layer?[LastTurn - 1];
    private int _started;
    // Admission hint only. Cancellation can still interrupt the producer.
    private int _expectNext;
    private volatile bool _extended;
    internal bool Extended => _extended;
    private volatile bool _pressure;
    internal bool Pressure => _pressure;
    internal void MarkPressure() => _pressure = true;
    internal void SetHorizon(int turn) => _extended = turn > 3;
    internal bool CanPublishDeeper => Volatile.Read(ref _expectNext) != 0;
    internal void ExpectNext(bool pending) => Volatile.Write(ref _expectNext, pending ? 1 : 0);
    internal bool Begin(int index) => index == Producer && Interlocked.Exchange(ref _started, 1) == 0;

    internal void Publish(int turn, Seed[] seeds, int settled, int distinct, int expansions, long ms, long work)
    {
        if (seeds.Length > Capacity) throw new ArgumentOutOfRangeException(nameof(seeds));
        var layer = new Layer(seeds, $"T{turn}:settled={settled},distinct={distinct},seeds={seeds.Length}," +
            $"engine={seeds.Count(s => s.Family == OpeningFamily.Engine)}," +
            $"guard={seeds.Count(s => s.Family == OpeningFamily.Guard)}," +
            $"tempo={seeds.Count(s => s.Family == OpeningFamily.Tempo)}," +
            $"cycle={seeds.Count(s => s.Family == OpeningFamily.Cycle)},conversions={seeds.Count(s => s.Conversion)}," +
            $"expanded={expansions},work={work},ms={ms}");
        if (Interlocked.CompareExchange(ref _layers[turn - 2], layer, null) != null)
            throw new InvalidOperationException("Duplicate tactical layer.");
    }

    internal string Summary
    {
        get
        {
            List<string> levels = [];
            for (int i = 0; i < _layers.Length && Volatile.Read(ref _layers[i]) is { } layer; i++)
                levels.Add($"{layer.Summary},dispatched={BitOperations.PopCount((uint)Volatile.Read(ref layer.Claimed))}," +
                    $"restarted={BitOperations.PopCount((uint)Volatile.Read(ref layer.Restarted))}");
            return levels.Count == 0 ? "pending" : string.Join(';', levels);
        }
    }

    // Independent probes must not consume the normal, striped repair seats.
    // Select one distinct prefix atomically; no search runs under a pool lock.
    internal Seed? TakeRestart(int round, OpeningFamily preferred)
    {
        for (int step = 0; step < 3; step++)
        {
            int depth = (round + step) % 3;
            if (Volatile.Read(ref _layers[depth]) is not { } layer) continue;
            while (true)
            {
                int taken = Volatile.Read(ref layer.Restarted);
                int best = -1;
                (bool, bool, bool, int, int, int) priority = default;
                for (int i = 0; i < layer.Seeds.Length; i++)
                {
                    if ((taken & (1 << i)) != 0) continue;
                    var s = layer.Seeds[i];
                    var rank = (depth != 0 && s.Conversion, s.Potions == 0,
                        round != 0 && s.Family == preferred, s.Variety, -s.HpLost, -s.Price);
                    if (best < 0 || rank.CompareTo(priority) > 0) (best, priority) = (i, rank);
                }
                if (best < 0) break;
                int bit = 1 << best;
                if ((Interlocked.Or(ref layer.Restarted, bit) & bit) == 0) return layer.Seeds[best];
            }
        }
        return null;
    }

    // A process can borrow an immutable receipt without consuming a local
    // lane's quota. Keep the packet to at most three complete turns.
    internal Seed? Peek(OpeningFamily preferred)
    {
        var alternate = preferred switch
        {
            OpeningFamily.Engine => OpeningFamily.Cycle,
            OpeningFamily.Cycle => OpeningFamily.Engine,
            OpeningFamily.Guard => OpeningFamily.Tempo,
            _ => OpeningFamily.Guard,
        };
        for (int turn = LastTurn - 1; turn >= 2; turn--)
            if (Volatile.Read(ref _layers[turn - 2]) is { Seeds.Length: > 0 } layer)
            {
                Seed? fallback = null;
                Seed? result = null;
                foreach (var seed in layer.Seeds)
                {
                    if (seed.Family == alternate) fallback ??= seed;
                    if (seed.Family != preferred) continue;
                    // Let the tempo worker repair an affordable opener. A
                    // local lane already probes the highest raw tempo score.
                    if (result == null || preferred == OpeningFamily.Tempo &&
                        seed.Price + (long)seed.HpLost < result.Price + (long)result.HpLost)
                        result = seed;
                }
                return result ?? fallback ?? layer.Seeds[0];
            }
        return null;
    }

    // The consumer may start before the producer. Never block an ILS lane.
    // Stripe each layer independently. A faster helper cannot take a slower
    // lane's first setup while that lane is completing a walk.
    internal Seed? Take(OpeningFamily preferred, int lane, int latestTurn = LastTurn)
    {
        for (int t = latestTurn - 2; t >= 0; --t)
        {
            if (Volatile.Read(ref _layers[t]) is not { } layer) continue;
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < layer.Seeds.Length; i++)
                {
                    int bit = 1 << i;
                    if (!PrivateSetup && Producer > 1 && (i % 3 + i / 3) % Producer != lane % Producer) continue;
                    if (pass == 0 && layer.Seeds[i].Family != preferred || (Volatile.Read(ref layer.Claimed) & bit) != 0)
                        continue;
                    if ((Interlocked.Or(ref layer.Claimed, bit) & bit) == 0) return layer.Seeds[i];
                }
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
