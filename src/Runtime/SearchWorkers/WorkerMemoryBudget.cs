namespace CombatSolver;

// All child processes owned by this game host share one ledger, across overlapping searches.
internal sealed class WorkerMemoryBudget(long limit, long startupReserve, long growthReserve)
{
    internal const long LimitBytes = 8_000_000_000L;
    private readonly object gate = new();
    private readonly List<Lease> leases = [];

    internal int ActiveLeases { get { lock (gate) return leases.Count; } }

    internal Lease? TryReserve(Func<long?> readResidentBytes)
    {
        lock (gate)
        {
            var lease = new Lease(this, readResidentBytes);
            // A waiting hot spare must never displace a running request.
            int idle = leases.FindIndex(l => l.Idle);
            leases.Insert(idle < 0 ? leases.Count : idle, lease);
            bool admitted = false;
            try
            {
                Evaluate();
                admitted = !leases.Any(other => other.Stopping);
                return admitted ? lease : null;
            }
            finally { if (!admitted) leases.Remove(lease); }
        }
    }

    private void Evaluate()
    {
        long planned = 0;
        foreach (Lease lease in leases)
        {
            long? resident = lease.Sample();
            if (resident is null || resident < 0 || resident > limit)
                lease.Stopping = true;
            if (lease.Stopping)
                continue;

            // Before ROOT the process has not mapped all dependencies. Afterwards
            // charge sampled RSS plus per-process slack, retaining the shared growth reserve.
            long rss = resident!.Value;
            long accounted = lease.Restored && rss > 0
                ? Math.Max(startupReserve / 3, rss + startupReserve / 6)
                : Math.Max(rss, startupReserve);
            if (accounted > limit - growthReserve - planned)
                lease.Stopping = true;
            else
                planned += accounted;
        }
    }

    internal sealed class Lease(WorkerMemoryBudget owner, Func<long?> sample) : IDisposable
    {
        internal Func<long?> Sample { get; } = sample;
        internal bool Restored { get; private set; }
        internal void MarkRootRestored() { lock (owner.gate) Restored = true; }
        internal bool Stopping { get; set; }
        internal bool Idle { get; private set; }

        internal void MarkIdle()
        {
            lock (owner.gate)
            {
                Idle = true;
                owner.leases.Remove(this);
                owner.leases.Add(this);
            }
        }

        internal void MarkActive()
        {
            lock (owner.gate)
            {
                if (!Idle) return;
                Idle = false;
                owner.leases.Remove(this);
                int firstIdle = owner.leases.FindIndex(l => l.Idle);
                owner.leases.Insert(firstIdle < 0 ? owner.leases.Count : firstIdle, this);
            }
        }

        internal bool CanContinue()
        {
            lock (owner.gate)
            {
                owner.Evaluate();
                return !Stopping;
            }
        }

        public void Dispose()
        {
            lock (owner.gate)
                owner.leases.Remove(this);
        }
    }
}
