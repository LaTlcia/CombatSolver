using System.Reflection;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver.Engine.Common;

internal sealed partial class PredictionStateStore
{
    // Called only after a boundary hash match. The store has no semantic equality
    // contract for arbitrary extension objects. Only simple internal scalar mirrors
    // can be compared here; a reference-bearing transaction is a cache miss.
    internal bool SameBoundaryValues(PredictionStateStore other,
        IReadOnlyList<PowerModel> left, IReadOnlyList<PowerModel> right)
    {
        if ((_states?.Count ?? 0) != (other._states?.Count ?? 0)
            || (_modelAliases?.Count ?? 0) != (other._modelAliases?.Count ?? 0)) return false;
        if (_modelAliases != null)
            foreach (var alias in _modelAliases)
            {
                if (Match(alias.Key) is not { } source || Match(alias.Value) is not { } target
                    || !other._modelAliases!.TryGetValue(source, out var mapped)
                    || !ReferenceEquals(target, mapped)) return false;
            }
        if (_states == null) return true;
        foreach (var (key, value) in _states)
        {
            var type = value.GetType();
            if (type.Assembly != typeof(PredictionStateStore).Assembly || type.BaseType != typeof(object)
                || Match(key.Model) is not { } model
                || !other._states!.TryGetValue((model, key.StateType), out var peer)
                || peer.GetType() != type) return false;
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                object? v = field.GetValue(value), w = field.GetValue(peer);
                if (v == null && w == null) continue;
                if (!(field.FieldType.IsPrimitive || field.FieldType.IsEnum || field.FieldType == typeof(decimal)
                    || field.FieldType == typeof(string)) || !Equals(v, w)) return false;
            }
        }
        return true;

        AbstractModel? Match(AbstractModel model)
        {
            if (model is not PowerModel) return model;
            for (int i = 0; i < left.Count; i++)
                if (ReferenceEquals(left[i], model)) return right[i];
            // Inactive or retired listeners may still have state. Only the same
            // frozen root model can serve as the identity in that case.
            return model;
        }
    }
}
