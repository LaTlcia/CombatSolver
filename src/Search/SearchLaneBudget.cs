namespace CombatSolver;

// One request, in its native unit (solo expansions or joint transitions).
// An outstanding grant is never revoked. Only the owner of a stopped lane can
// refund its unspent portion, so no two lanes can spend the same last node.
internal sealed class SearchLaneBudget
{
    internal sealed class Lane
    {
        private readonly SearchLaneBudget _owner;
        internal readonly int Index, Guaranteed;
        internal int Granted, Improvements, Weight;
        internal int? Charged;
        internal int Limit => Volatile.Read(ref Granted);
        internal int Capacity => _owner.Capacity;

        internal Lane(SearchLaneBudget owner, int index, int initial)
            => (_owner, Index, Guaranteed, Granted) = (owner, index, initial, initial);

        // All regular expansion checks only read this lane's own ceiling.
        internal int LimitFor(int used)
        {
            int limit = Limit;
            return used < limit ? limit : _owner.Refill(this, used);
        }

        // Called only after the candidate beat the request incumbent on replay.
        internal void Improved()
        {
            lock (_owner._gate)
            {
                Improvements++;
                Weight = Math.Min(48, Weight + 12);
            }
        }

        internal void Finish(int charged)
        {
            lock (_owner._gate)
            {
                if (Charged.HasValue || charged < 0 || charged > Granted)
                    throw new InvalidOperationException($"Invalid lane {Index} debit: {charged}/{Granted}.");
                Charged = charged;
                _owner._available += Granted - charged;
            }
        }
    }

    private readonly Lock _gate = new();
    private readonly Lane[] _lanes;
    private readonly int _tranche;
    private int _available;
    internal int Capacity { get; }
    internal Lane this[int index] => _lanes[index];

    internal SearchLaneBudget(int capacity, int count, int primary)
    {
        if (count is < 1 or > 4 || capacity < 1 || primary < capacity - capacity / 2 ||
            capacity - primary < count - 1 || count == 1 && primary != capacity)
            throw new ArgumentOutOfRangeException(nameof(primary));
        Capacity = capacity;
        _lanes = new Lane[count];
        _lanes[0] = new(this, 0, primary);
        if (count == 1) return;
        int probe = Math.Max(1, (capacity - primary) / 2 / (count - 1));
        for (int i = 1; i < count; i++) _lanes[i] = new(this, i, probe);
        _available = capacity - primary - probe * (count - 1);
        _tranche = Math.Max(4 * count, (_available + 7) / 8);
    }

    private int Refill(Lane requester, int used)
    {
        lock (_gate)
        {
            if (requester.Charged.HasValue || used > requester.Granted)
                throw new InvalidOperationException($"Invalid lane {requester.Index} refill: {used}/{requester.Granted}.");
            if (_available == 0 || used < requester.Granted) return requester.Granted;

            // Divide a small tranche across ALL active lanes so thread scheduling
            // cannot turn the flexible pool into a first-come-first-served queue.
            // A verified advance earns four times the baseline weight for the
            // next round; its extra weight halves at every subsequent distribution.
            int total = 0;
            foreach (var lane in _lanes)
                if (!lane.Charged.HasValue) total += 4 + lane.Weight;
            int amount = Math.Min(_available, _tranche);
            int granted = 0;
            foreach (var lane in _lanes)
            {
                if (lane.Charged.HasValue) continue;
                int part = (int)((long)amount * (4 + lane.Weight) / total);
                lane.Weight /= 2;
                Volatile.Write(ref lane.Granted, lane.Granted + part);
                granted += part;
            }
            Volatile.Write(ref requester.Granted, requester.Granted + (amount - granted));
            _available -= amount;
            return requester.Granted;
        }
    }

    public override string ToString()
    {
        lock (_gate) return $"capacity={Capacity} free={_available} guaranteed/granted/charged/improvements=[" +
            string.Join(',', _lanes.Select(l => $"{l.Guaranteed}/{l.Granted}/{l.Charged}/{l.Improvements}")) + "]";
    }
}
