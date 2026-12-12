using System.Numerics;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private sealed class TurnFrontier(int width) : TurnCandidateQueue<SearchNode>(width)
    {
        public void Add(SearchNode node, SearchNode turnParent)
        {
            SimulationSnapshot s = node.Snapshot;
            Add(node, turnParent, new TurnFeatures(s.CumulativePlayerHpLost,
                BitOperations.PopCount((uint)s.PersistentSetupTraits), s.PersistentBuffValue,
                s.ReachableHandValue, s.EnemyHp));
        }
    }
}

internal readonly record struct TurnFeatures(int Loss, int ActiveSetupKinds, int ActiveBuffValue,
    int ReachableHandValue, int EnemyHp);

// One queue per turn. A wave reserves distinct candidates for loss, active powers and
// the actual new hand. Unselected prefixes stay in deferred until another wave can run.
internal class TurnCandidateQueue<T>(int width) where T : class
{
    private readonly record struct Entry(T Node, T TurnParent, TurnFeatures Features, long Order);

    private readonly int seats = width > 0 ? width : throw new ArgumentOutOfRangeException(nameof(width));
    private readonly List<Entry> active = [];
    private readonly List<Entry> deferred = [];
    private long sequence, previousCutoff;
    private int lane, picks, waves;
    public int Count => active.Count + deferred.Count;
    public int DeferredCount => deferred.Count;
    public int Refills { get; private set; }
    public int FeedbackPicks { get; private set; }

    public void Add(T node, T turnParent, TurnFeatures features)
        => deferred.Add(new(node, turnParent, features, sequence++));

    public T? Take(TurnBellman<T> values, bool feedback)
    {
        if (active.Count == 0) Fill();
        if (active.Count == 0) return null;

        // Alternating evidence-driven and ordinary slots gives unknown candidates a turn.
        // A parent's witnessed cost is a queue hint for siblings only. It is never
        // installed as a bound or as a witnessed win on the sibling.
        int chosen = 0;
        if (feedback && picks % 2 == 0 && active.Count > 1)
        {
            WinCost? best = values.NearbyWitness(active[0].Node, active[0].TurnParent, out bool specific);
            for (int i = 1; i < active.Count; i++)
            {
                WinCost? next = values.NearbyWitness(active[i].Node, active[i].TurnParent, out bool inBranch);
                if (next is not { } witness) continue;
                bool better = inBranch != specific ? inBranch : !best.HasValue || witness.CompareTo(best.Value) < 0;
                if (!better) continue;
                best = next;
                specific = inBranch;
                chosen = i;
            }
            if (chosen != 0) FeedbackPicks++;
        }
        picks++;
        T node = active[chosen].Node;
        active.RemoveAt(chosen);
        return node;
    }

    private void Fill()
    {
        int size = Math.Min(seats, deferred.Count);
        // In streaming DFS, freshly generated strong branches might otherwise displace
        // the oldest deferred candidate every time. Reserve one later seat for it.
        bool includeOldest = size != 0 && deferred[0].Order < previousCutoff
            && (size > 1 || waves % 2 == 1);
        for (int n = 0; n < size; n++)
        {
            int chosen = 0;
            if (!includeOldest || n != size - 1 || deferred[0].Order >= previousCutoff)
            {
                for (int i = 1; i < deferred.Count; i++)
                    if (Compare(deferred[i], deferred[chosen], lane) < 0)
                        chosen = i;
                lane = (lane + 1) % 3;
            }
            Entry entry = deferred[chosen];
            if (entry.Order < previousCutoff) Refills++;
            active.Add(entry);
            deferred.RemoveAt(chosen);
        }
        if (size != 0) waves++;
        previousCutoff = sequence;
    }

    private static int Compare(Entry a, Entry b, int lane)
    {
        TurnFeatures left = a.Features, right = b.Features;
        int cmp = lane switch
        {
            0 => left.Loss.CompareTo(right.Loss),
            1 => right.ActiveSetupKinds.CompareTo(left.ActiveSetupKinds),
            _ => right.ReachableHandValue.CompareTo(left.ReachableHandValue),
        };
        if (cmp == 0 && lane == 1) cmp = right.ActiveBuffValue.CompareTo(left.ActiveBuffValue);
        if (cmp == 0) cmp = left.EnemyHp.CompareTo(right.EnemyHp);
        return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
    }
}
