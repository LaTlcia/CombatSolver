using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace CombatSolver;

// Capture before EndCombatInternal clears history and applies post-combat relic healing.
internal sealed class TeamHealthLedger : IDisposable
{
    internal readonly record struct Seat(int Hp, int Damage, int Direct, int Healed);

    private sealed class Observer(Creature actor)
    {
        internal readonly int InitialHp = actor.CurrentHp;
        private readonly int initialDirect = DirectKillCostPatch.Read(actor);
        private int healed;

        internal void Attach() => actor.CurrentHpChanged += OnHpChanged;
        internal void Detach() => actor.CurrentHpChanged -= OnHpChanged;
        private void OnHpChanged(int before, int after) => healed += Math.Max(0, after - before);

        internal Seat Read(DamageReceivedEntry[] hits) => new(actor.CurrentHp,
            hits.Where(hit => hit.Receiver == actor).Sum(hit => hit.Result.UnblockedDamage),
            DirectKillCostPatch.Read(actor) - initialDirect, healed);
    }

    private readonly int start = CombatManager.Instance.History.Entries.Count();
    private readonly Dictionary<ulong, Observer> observers;
    private Dictionary<ulong, Seat>? frozen;

    internal TeamHealthLedger(CombatState state)
    {
        observers = state.Players.ToDictionary(p => p.NetId, p => new Observer(p.Creature));
        foreach (var observer in observers.Values) observer.Attach();
    }

    internal bool IsFrozen => frozen != null;
    internal Seat this[ulong player] => (frozen ?? throw new InvalidOperationException("Missing kill snapshot"))[player];

    internal void Freeze()
    {
        if (IsFrozen) return;
        var hits = CombatManager.Instance.History.Entries.Skip(start).OfType<DamageReceivedEntry>().ToArray();
        frozen = observers.ToDictionary(pair => pair.Key, pair => pair.Value.Read(hits));
    }

    internal void Verify(TeamMemberOutcome[] predicted)
    {
        if (frozen == null || frozen.Count != predicted.Length ||
            predicted.Select(p => p.PlayerId).Distinct().Count() != frozen.Count)
            throw new InvalidDataException("Missing or duplicate team ledger seat");
        foreach (var seat in predicted)
        {
            var expected = new Seat(seat.HpAfter, seat.HpLost - seat.DirectKillHpLost, seat.DirectKillHpLost, seat.HpRecovered);
            if (!frozen.TryGetValue(seat.PlayerId, out var actual) || actual != expected ||
                observers[seat.PlayerId].InitialHp - actual.Damage - actual.Direct + actual.Healed != actual.Hp)
                throw new InvalidDataException($"Team ledger mismatch player={seat.PlayerId} native={actual} predicted={expected}");
        }
    }

    public void Dispose()
    {
        foreach (var observer in observers.Values) observer.Detach();
    }
}
