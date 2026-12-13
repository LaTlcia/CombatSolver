using System.Diagnostics;

namespace CombatSolver;

// Hard debits use solo expansions or joint transitions. The solo slice clock
// uses actual transitions as fan-out can vary by an order of magnitude.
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
        internal int LaneCount => _owner._lanes.Length;
        internal IlsOpeningPool? OpeningPool => _owner._openingPool;
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _lastCheck, _elapsed;
        private int _slices, _quiet, _tail, _novel, _newOpenings, _advances;
        internal int Transitions;
        private int _attempts, _restarts, _accepted;
        private string? _reason, _searchSummary;
        internal string? StopReason => _reason;
        private bool _retired;
        private StateFingerprint? _lastOpening;

        internal Lane(SearchLaneBudget owner, int index, int initial)
        {
            (_owner, Index, Guaranteed, Granted) = (owner, index, initial, initial);
            _lastCheck = _started;
        }

        internal int LimitFor(int used)
        {
            int limit = Limit;
            return used < limit ? limit : _owner.Refill(this, used);
        }

        // Called by this lane only. A helper can retire at a normal ILS boundary,
        // never in the middle of an action or before a replayed victory exists.
        internal int LimitFor(int used, int transitions)
        {
            if (!_owner._solo) return LimitFor(used);
            if (_retired) return used;
            long now = Stopwatch.GetTimestamp();
            if (transitions - Transitions >= 1024 || now - _lastCheck >= Stopwatch.Frequency * 3 / 20)
            {
                _lastCheck = now;
                lock (_owner._gate)
                {
                    Transitions = transitions;
                    _slices++;
                    Weight = Weight / 2 + _newOpenings;
                    if (_owner._won && Index != 0)
                    {
                        // Protect balanced exploration, including the last helper.
                        // Only a dominant idle lane or a stale post-primary tail
                        // can be retired. A fresh win earns another full window.
                        if (_owner[0].Charged.HasValue) _tail++;
                        int patience = 32 + (_newOpenings > 0 ? 8 : 0);
                        if (++_quiet >= patience && (_tail >= 12 ||
                            !_owner[0].Charged.HasValue && _owner.Dominates(this))) _retired = true;
                    }
                    _newOpenings = 0;
                }
            }
            return _retired ? used : LimitFor(used);
        }

        internal void ObserveOpening(StateFingerprint state)
        {
            if (!_owner._solo || _lastOpening == state || _newOpenings >= 4 || _owner._openingsFull) return;
            _lastOpening = state;
            lock (_owner._gate)
            {
                // This bounded set awards novelty only. It never prunes a state.
                if (_owner._openingsFull || !_owner._openings.Add(state)) return;
                _owner._openingsFull = _owner._openings.Count >= 512;
                _newOpenings++;
                _novel++;
            }
        }

        // Only strictly better, replayed candidates receive credit. An advance
        // of the shared frontier is worth more than a lane's private incumbent.
        internal void Improved() => Improved(true);

        internal void Improved(bool global)
        {
            lock (_owner._gate)
            {
                _owner._won = true;
                _advances++;
                if (global)
                {
                    Improvements++;
                    _tail = 0;
                }
                _quiet = global ? 0 : Math.Max(0, _quiet - 8);
                Weight = Math.Min(48, Weight + (global ? 12 : 4));
            }
        }

        internal void ReportStop(string reason, int attempts, int restarts, int accepted, string? searchSummary = null)
        {
            lock (_owner._gate)
            {
                _reason = _retired && reason == "nodes" ? "idle_slices" : reason;
                _searchSummary = searchSummary;
                (_attempts, _restarts, _accepted) = (attempts, restarts, accepted);
            }
        }

        internal void Finish(int charged, string? reason = null)
        {
            lock (_owner._gate)
            {
                if (Charged.HasValue || charged < 0 || charged > Granted)
                    throw new InvalidOperationException($"Invalid lane {Index} debit: {charged}/{Granted}.");
                Charged = charged;
                _elapsed = (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
                _reason = reason ?? _reason ?? "completed";
                _owner._available += Granted - charged;
            }
        }

        internal string Summary => $"{Index}:stop={_reason ?? "running"},ms={_elapsed},slices={_slices}," +
            $"openings={_novel},advances={_advances},improvements={Improvements}," +
            $"attempts={_attempts},restarts={_restarts},accepted={_accepted}" +
            (_searchSummary == null ? "" : $" {_searchSummary}");
    }

    private readonly Lock _gate = new();
    private readonly Lane[] _lanes;
    private readonly int _tranche;
    private readonly bool _solo;
    private readonly IlsOpeningPool? _openingPool;
    private readonly HashSet<StateFingerprint> _openings = [];
    private volatile bool _openingsFull;
    private int _available;
    private bool _won;
    internal int Capacity { get; }
    internal Lane this[int index] => _lanes[index];

    internal SearchLaneBudget(int capacity, int count, int primary, bool solo = false)
    {
        if (count is < 1 or > 4 || capacity < 1 || primary < capacity - capacity / 2 ||
            capacity - primary < count - 1 || count == 1 && primary != capacity)
            throw new ArgumentOutOfRangeException(nameof(primary));
        Capacity = capacity;
        _solo = solo;
        _lanes = new Lane[count];
        _lanes[0] = new(this, 0, primary);
        if (count == 1) return;
        if (solo) _openingPool = new IlsOpeningPool(count - 1);
        int slice = solo ? 128 : 1024;
        int probe = Math.Clamp((capacity - primary) / 2 / (count - 1), 1, slice);
        for (int i = 1; i < count; i++) _lanes[i] = new(this, i, probe);
        _available = capacity - primary - probe * (count - 1);
        _tranche = Math.Clamp((_available + 7) / 8, 4 * count, slice * count);
    }

    // Already holding _gate. Count finished work too so another lane leaving
    // doesn't suddenly inflate this lane's share. Keep the final pair running.
    private bool Dominates(Lane current)
    {
        int active = 0;
        long total = 0;
        foreach (var lane in _lanes)
        {
            total += lane.Transitions;
            if (!lane.Charged.HasValue) active++;
        }
        return active > 2 && 2L * current.Transitions > total;
    }

    private int Refill(Lane requester, int used)
    {
        lock (_gate)
        {
            if (requester.Charged.HasValue || used > requester.Granted)
                throw new InvalidOperationException($"Invalid lane {requester.Index} refill: {used}/{requester.Granted}.");
            if (_available == 0 || used < requester.Granted) return requester.Granted;

            // Distribute a small tranche rather than granting the first thread
            // to arrive all remaining work. A stopped lane refunds its balance.
            int total = 0;
            foreach (var lane in _lanes)
                if (!lane.Charged.HasValue) total += 4 + lane.Weight;
            int amount = Math.Min(_available, _tranche);
            int granted = 0;
            foreach (var lane in _lanes)
            {
                if (lane.Charged.HasValue) continue;
                int part = (int)((long)amount * (4 + lane.Weight) / total);
                if (!_solo) lane.Weight /= 2;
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
            string.Join(',', _lanes.Select(l => $"{l.Guaranteed}/{l.Granted}/{l.Charged}/{l.Improvements}")) + "]" +
            (_solo ? $" laneStats=[{string.Join(" | ", _lanes.Select(l => l.Summary))}]" : "");
    }
}
