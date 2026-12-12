using System.Reflection;
using CombatSolver.Engine.Common;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class SimulatedCombatState : IDeferredPowerFork
{
    // Exact native types only. No per-applier identity, owned references, private
    // initialization or clone overrides. Ritual has one additional value bit.
    private static readonly HashSet<Type> ScalarPowerTypes = new Type[]
    {
        typeof(StrengthPower), typeof(DexterityPower), typeof(FocusPower),
        typeof(WeakPower), typeof(VulnerablePower), typeof(FrailPower),
        typeof(ArtifactPower), typeof(RitualPower), typeof(ThornsPower), typeof(PlatingPower),
        typeof(BlurPower), typeof(IntangiblePower), typeof(BufferPower), typeof(NoDrawPower),
        typeof(BlockNextTurnPower), typeof(EnergyNextTurnPower), typeof(DrawCardsNextTurnPower),
        typeof(FeelNoPainPower), typeof(CorruptionPower), typeof(RagePower), typeof(EnragePower),
    }.Where(IsNativeScalarShape).ToHashSet();

    private static bool IsNativeScalarShape(Type type)
    {
        const BindingFlags declared = BindingFlags.DeclaredOnly | BindingFlags.Instance
            | BindingFlags.NonPublic | BindingFlags.Public;
        var fields = type.GetFields(declared);
        return type.BaseType == typeof(PowerModel) && type.IsSealed
            && (fields.Length == 0 || (type == typeof(RitualPower) && fields is [{ Name: "_wasJustAppliedByEnemy" }]))
            && type.GetMethods(declared).All(method => method.Name is not
                ("InitInternalData" or "DeepCloneFields" or "AfterCloned" or "get_InstanceType" or "get_OwnerIsSecondaryEnemy"));
    }

    private readonly bool _scalarProjection;
    private bool IsScalarPower(Type type) => _scalarProjection && ScalarPowerTypes.Contains(type);

    // Template is canonical or a private frozen copy, never a live/parent listener.
    // Once published to a hook the branch model becomes authoritative, including
    // writes through retained references. No child holds a reference to that model.
    private sealed record PowerIdentity(Creature Owner, PowerModel Template, Creature? Applier, Creature? Target);

    private struct CompactPowerSlot(Creature owner, PowerModel template, Creature? applier, int turnStart = 0)
    {
        private PowerIdentity _identity = new(owner, template, applier, template.Target);
        public readonly Creature Owner => _identity.Owner;
        public readonly PowerModel Template => _identity.Template;
        public PowerModel? Model;
        private int _amount;
        private int _turnStart = turnStart;
        private bool _skip = template.SkipNextDurationTick;
        private bool _ritualDelay = template is RitualPower { _wasJustAppliedByEnemy: true };

        public int Amount
        {
            readonly get => Model?._amount ?? _amount;
            set { if (Model is { } power) power._amount = value; else _amount = value; }
        }

        public bool Skip
        {
            readonly get => Model?.SkipNextDurationTick ?? _skip;
            set { if (Model is { } power) power.SkipNextDurationTick = value; else _skip = value; }
        }

        public bool RitualDelay
        {
            readonly get => (Model as RitualPower)?._wasJustAppliedByEnemy ?? _ritualDelay;
            set { if (Model is RitualPower ritual) ritual._wasJustAppliedByEnemy = value; else _ritualDelay = value; }
        }

        public void StartTurn()
        {
            if (Model is { } power) power.AmountOnTurnStart = power.Amount;
            else _turnStart = _amount;
        }

        public PowerModel Materialize()
        {
            if (Model != null) return Model;
            var model = PredictionUtils.MaterializeScalarPower(Template);
            model._owner = Owner;
            model._target = _identity.Target;
            model._applier = _identity.Applier;
            model._amount = _amount;
            model.AmountOnTurnStart = _turnStart;
            model.SkipNextDurationTick = _skip;
            if (model is RitualPower ritual) ritual._wasJustAppliedByEnemy = _ritualDelay;
            return Model = model;
        }

        public void Detach(PredictionForkContext context, SimulatedCombatState fork)
        {
            if (Model is not { } source) return;
            _amount = source._amount;
            _turnStart = source.AmountOnTurnStart;
            _skip = source.SkipNextDurationTick;
            _ritualDelay = source is RitualPower { _wasJustAppliedByEnemy: true };
            // Weak, Vulnerable and Plating each own a native numeric DynamicVar.
            // Only a changed variable needs a fresh frozen template.
            var frozen = PredictionUtils.SameScalarVariables(source, Template)
                ? Template : PredictionUtils.CloneModelForSimulation(source);
            if (!ReferenceEquals(frozen, Template) || source.Applier != _identity.Applier || source.Target != _identity.Target)
                _identity = new(Owner, frozen, source.Applier, source.Target);
            Model = null;
            context.RegisterDeferredPower(source, fork);
        }
    }

    private CompactPowerSlot[]? _compactPowers;
    private int _compactPowerCount;

    internal bool HasOnlyScalarPowers()
    {
        if (!_rootMaterialized || _powers != null || _addedPowerInstances != null || !CanReuseHookListenerCache)
            return false;
        if (_listenerPlan != null) return true;
        // A summoned actor may have its own unbound native Powers.
        var actors = Creatures;
        for (int i = 0; i < actors.Count; i++)
            if (!_rootCreatures.Contains(actors[i])) return false;
        return true;
    }

    private int CompactIndex(Creature owner, Type type)
    {
        for (int i = 0; i < _compactPowerCount; i++)
        {
            ref readonly var slot = ref _compactPowers![i];
            if (ReferenceEquals(slot.Owner, owner) && slot.Template.GetType() == type)
                return i;
        }
        return -1;
    }

    private int AddCompactPower(Creature owner, PowerModel template, Creature? applier, int turnStart = 0)
    {
        if (_compactPowerCount == (_compactPowers?.Length ?? 0))
            Array.Resize(ref _compactPowers, Math.Max(2, _compactPowerCount * 2));
        _compactPowers![_compactPowerCount] = new(owner, template, applier, turnStart);
        return _compactPowerCount++;
    }

    private int AcquireScalar<T>(Creature owner, T prototype, Creature? applier) where T : PowerModel
    {
        int index = CompactIndex(owner, typeof(T));
        if (index >= 0 && _compactPowers![index].Amount != 0)
            return index;
        T? existing = index >= 0 || _rootCreatures.Contains(owner) ? null : owner.GetPower<T>();
        if (existing != null)
            return CaptureScalar(existing);
        PowerModel template = prototype.IsMutable ? PredictionUtils.CloneModelForSimulation(prototype) : prototype;
        if (index < 0)
            index = AddCompactPower(owner, template, applier);
        else
            _compactPowers![index] = new(owner, template, applier);
        InvalidateHookListeners();
        return index;
    }

    private int CaptureScalar(PowerModel source)
    {
        PowerModel template = PredictionUtils.CloneModelForSimulation(source);
        int index = AddCompactPower(source.Owner, template, source.Applier, source.AmountOnTurnStart);
        ref var slot = ref _compactPowers![index];
        slot.Amount = source.Amount;
        UpdateScalarListenerOrder(index, 0, slot.Amount);
        return index;
    }

    private void SetScalarAmount(int index, int amount)
    {
        ref var slot = ref _compactPowers![index];
        int previous = slot.Amount;
        slot.Amount = Math.Clamp(amount, -999_999_999, 999_999_999);
        UpdateScalarListenerOrder(index, previous, slot.Amount);
    }

    private void UpdateScalarListenerOrder(int index, int previous, int amount)
    {
        if ((previous == 0) == (amount == 0)) return;
        ref readonly var slot = ref _compactPowers![index];
        var entry = new ListenerBinding(null, null, null, index);
        if (amount != 0)
            (_powerListenerOrder ??= []).Add(entry);
        else
        {
            _powerListenerOrder?.Remove(entry);
            var key = (slot.Owner, slot.Template.GetType());
            if (_rootPowerAmounts.ContainsKey(key))
                (_retiredRootPowerSlots ??= []).Add(key);
        }
        InvalidateHookListeners();
    }

    private int ApplyScalar<T>(T incoming, Creature owner, Creature? applier, int amount) where T : PowerModel
    {
        int index = AcquireScalar(owner, incoming, applier);
        ref var slot = ref _compactPowers![index];
        int previous = slot.Amount;
        SetScalarAmount(index, previous + amount);
        if (previous == 0 && slot.Amount != 0 && owner.Side == CombatSide.Player
            && CurrentSide == CombatSide.Enemy && incoming.Type == PowerType.Debuff)
            slot.Skip = true;
        if (incoming is RitualPower && previous <= 0 && slot.Amount > 0 && owner.IsEnemy && CurrentSide == CombatSide.Enemy)
            slot.RitualDelay = true;
        int applied = slot.Amount - previous;
        RecordPowerAmountChange(incoming, owner, applied, applier);
        RecordPossessedStatChange(incoming, owner, applied, applier);
        return applied;
    }

    private void ForkCompactPowers(SimulatedCombatState fork, PredictionForkContext context)
    {
        if (_compactPowerCount == 0) return;
        var slots = new CompactPowerSlot[_compactPowerCount];
        _compactPowers.AsSpan(0, _compactPowerCount).CopyTo(slots);
        fork._compactPowers = slots;
        fork._compactPowerCount = slots.Length;
        foreach (ref var slot in slots.AsSpan())
            slot.Detach(context, fork);
    }

    PowerModel IDeferredPowerFork.MaterializeFork(PowerModel source)
    {
        int index = CompactIndex(source.Owner, source.GetType());
        if (index < 0) throw new InvalidOperationException($"Missing Power slot for {source.Id.Entry}.");
        return _compactPowers![index].Materialize();
    }

    // Singletons are addressed by their slot or owner/type. Only genuine
    // multi-instance listeners need a per-instance reference mapping here.
    private ForkableList<ListenerBinding>? _powerListenerOrder;

    private ForkableList<ListenerBinding>? ForkPowerOrder(PredictionForkContext context)
    {
        if (_powerListenerOrder == null) return null;
        if (_addedPowerInstances == null) return _powerListenerOrder.Fork();
        var result = new ForkableList<ListenerBinding>();
        foreach (var entry in _powerListenerOrder)
            result.Add(entry.Fixed is PowerModel power ? entry with { Fixed = context.RequireRemap(power) } : entry);
        return result;
    }

    // A segmented prefix never contains a card or orb. Keep the placement
    // decisions, not the previous branch's Power receivers. A roster, potion
    // or Power membership change invalidates the plan with the prefix.
    private readonly record struct ListenerBinding(AbstractModel? Fixed, Creature? Owner, Type? Type, int Slot);
    private ListenerBinding[]? _listenerPlan;

    private AbstractModel BindListener(in ListenerBinding entry)
        => entry.Fixed ?? (entry.Slot >= 0
            ? _compactPowers![entry.Slot].Materialize()
            : _powers![(entry.Owner!, entry.Type!)]);

    private ListenerBinding[]? CapturePowerPrefix(List<AbstractModel> listeners)
    {
        var plan = new ListenerBinding[listeners.Count];
        for (int i = 0; i < plan.Length; i++)
        {
            if (listeners[i] is not PowerModel power)
            {
                plan[i] = new(listeners[i], null, null, -1);
                continue;
            }
            int index = CompactIndex(power.Owner, power.GetType());
            if (index >= 0 && ReferenceEquals(_compactPowers![index].Model, power))
                plan[i] = new(null, null, null, index);
            else if (_powers?.GetValueOrDefault((power.Owner, power.GetType())) == power)
                plan[i] = new(null, power.Owner, power.GetType(), -1);
            else
                return null; // Unbound summon or opaque model. Retain the full producer.
        }
        return plan;
    }

    private AbstractModel[] BindPowerPrefix(ListenerBinding[] plan)
    {
        var result = new AbstractModel[plan.Length];
        for (int i = 0; i < plan.Length; i++)
            result[i] = BindListener(plan[i]);
        return result;
    }
}
