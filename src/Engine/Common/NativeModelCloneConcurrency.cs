using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using STS2RitsuLib.Cards.DynamicVars;

namespace CombatSolver.Engine.Common;

// Evidence belongs to one isolation scope on one thread. Patches installed between
// searches must be inspected again; no model or branch values enter this cache.
internal static class NativeModelCloneConcurrency
{
    [ThreadStatic] private static object? _scope;
    [ThreadStatic] private static Dictionary<Type, bool>? _types;
    [ThreadStatic] private static bool _metadataSafe;
    [ThreadStatic] private static long _independentCount;
    [ThreadStatic] private static long _lockedCount;

    // Lane diagnostics take deltas on the calling thread. Count completed model
    // copies, including the compact Power path, without contending across lanes.
    internal static (long Independent, long Locked) SnapshotCounts() => (_independentCount, _lockedCount);

    internal static void RecordClone(bool locked)
    {
        if (locked) _lockedCount++;
        else _independentCount++;
    }

    public static bool CanCloneIndependently(AbstractModel source)
    {
        object? scope = SimulationNotificationIsolation.ScopeIdentity;
        if (scope == null || !SimulationNotificationIsolation.FrozenLane ||
            source.GetType().Assembly != typeof(AbstractModel).Assembly)
            return false;
        // Read the backing field: selecting a clone path must never materialize shared
        // source variables. Attached card models and custom Power initialization retain
        // their original boundary until their extra callbacks are independently audited.
        DynamicVarSet? variables = source switch
        {
            CardModel card when card.Enchantment == null && card.Affliction == null => card._dynamicVars,
            PowerModel power => power._dynamicVars,
            _ => null,
        };
        if (variables == null)
            return false;
        foreach (var (_, variable) in new DynamicVarSetAccess.EntryEnumerable(variables))
        {
            if (variable.GetType().Assembly != typeof(AbstractModel).Assembly)
                return false;
        }
        if (!ReferenceEquals(_scope, scope))
        {
            _scope = scope;
            _types = [];
            _metadataSafe = HasConcurrentVariableMetadata();
        }
        if (!_metadataSafe)
            return false;
        Type type = source.GetType();
        if (!_types!.TryGetValue(type, out bool eligible))
        {
            Type owner = source is CardModel ? typeof(CardModel) : typeof(PowerModel);
            eligible = (source is CardModel ? HasAuditedCardClone(type)
                    : UsesUnpatchedStage(type, "DeepCloneFields", owner))
                && UsesUnpatchedStage(type, "AfterCloned", owner)
                && UsesUnpatchedStage(typeof(AbstractModel), "AfterCloned", typeof(AbstractModel))
                && (source is CardModel || HasDefaultPowerInitialization(type));
            _types.Add(type, eligible);
        }
        return eligible;
    }

    // Capture once per live root. A patched clone stage owns its initialization
    // and therefore keeps the complete native clone / remap path.
    internal static bool CanProjectScalarPowers()
        => UsesUnpatchedStage(typeof(AbstractModel), "DeepCloneFields", typeof(AbstractModel))
            && UsesUnpatchedStage(typeof(PowerModel), "DeepCloneFields", typeof(PowerModel))
            && UsesUnpatchedStage(typeof(AbstractModel), "AfterCloned", typeof(AbstractModel))
            && UsesUnpatchedStage(typeof(PowerModel), "AfterCloned", typeof(PowerModel))
            && UsesUnpatchedStage(typeof(PowerModel), "InitInternalData", typeof(PowerModel))
            && HasAuditedSetClone()
            && (!BaseLibCloneConcurrency.IsRequired || HasDefaultPowerInitialization(typeof(PowerModel))
                && HasConcurrentVariableMetadata());

    // RitsuLib 0.6.19 and 0.6.21 replace LINQ with a private, pre-sized
    // dictionary. Each entry still passes through DynamicVar.Clone, followed by
    // native owner initialization. The cost patch clones each modifier into a
    // fresh list. Inspect the replacement helper as well as the transpiler.
    private static bool HasAuditedSetClone()
        => HasAuditedClone(typeof(DynamicVarSet), "DynamicVarSetClonePatch", "CreateClonedDynamicVarSet")
            && HasExactPatches(AccessTools.Method(typeof(DynamicVarSet), nameof(DynamicVarSet.InitializeWithOwner)), [], []);

    private static bool HasAuditedClone(Type owner, string patchType, string helper)
    {
        MethodInfo? method = AccessTools.Method(owner, "Clone");
        if (method == null)
            return false;
        Patches? patches = Harmony.GetPatchInfo(method);
        if (patches == null)
            return true;
        if (patches.Prefixes.Count != 0 || patches.Postfixes.Count != 0 || patches.Finalizers.Count != 0
            || patches.InnerPrefixes.Count != 0 || patches.InnerPostfixes.Count != 0)
            return false;
        if (patches.Transpilers.Count == 0)
            return true;
        const string container = "STS2RitsuLib.Performance.Patches.CardCloneAndSerializationPatches";
        return patches.Transpilers.Count == 1
            && PredictionPlayerPotionCallbackAudit.IsReviewedRitsuPatch(patches.Transpilers[0], container + "+" + patchType, "Transpiler")
            && patches.Transpilers[0].PatchMethod.DeclaringType?.DeclaringType?.GetMethod(helper,
                BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly) is { } replacement
            && !PredictionPlayerPotionCallbackAudit.IsPatched(replacement);
    }

    // The 0.6.19/0.6.21 preview prefix checks thread-local debug depth and can only
    // clear the new clone's observer fields. No shared preview state is written.
    private static bool HasAuditedCardClone(Type type)
    {
        const string stage = "DeepCloneFields";
        if (!HasAuditedClone(typeof(CardEnergyCost), "CardEnergyCostClonePatch", "CloneLocalModifiers"))
            return false;
        if (UsesUnpatchedStage(type, stage, typeof(CardModel)))
            return true;
        if (type.GetMethod(stage, BindingFlags.Instance | BindingFlags.NonPublic)?.DeclaringType != typeof(CardModel))
            return false;
        Patches? patches = Harmony.GetPatchInfo(AccessTools.Method(typeof(CardModel), stage));
        return patches is { Prefixes.Count: 1, Postfixes.Count: 0, Transpilers.Count: 0, Finalizers.Count: 0 }
            && patches.InnerPrefixes.Count == 0 && patches.InnerPostfixes.Count == 0
            && PredictionPlayerPotionCallbackAudit.IsReviewedRitsuPatch(patches.Prefixes[0],
                "STS2RitsuLib.Diagnostics.DebugTools.RitsuDebugCardPreviewClonePatch", "Prefix")
            && patches.Prefixes[0].PatchMethod.Module.GetType("STS2RitsuLib.Diagnostics.DebugTools.RitsuDebugCardPreviewCloner")
                ?.GetMethod("get_IsCloning", BindingFlags.NonPublic | BindingFlags.Static) is { } depth
            && !PredictionPlayerPotionCallbackAudit.IsPatched(depth);
    }

    private static bool HasDefaultPowerInitialization(Type type)
        => UsesUnpatchedStage(typeof(AbstractModel), "DeepCloneFields", typeof(AbstractModel))
            && UsesUnpatchedStage(type, "InitInternalData", typeof(PowerModel))
            && HasExactPatches(AccessTools.PropertyGetter(typeof(PowerModel), nameof(PowerModel.DynamicVars)),
                [AccessTools.Method(typeof(PowerDynamicVarMaterializationGuardPatch), "Prefix")], []);

    private static bool HasConcurrentVariableMetadata()
    {
        Type? baseLibCopy = AccessTools.TypeByName("BaseLib.Extensions.DynamicVarExtensions+CloneTooltips");
        Type? ritsuCopy = AccessTools.TypeByName("STS2RitsuLib.Cards.Patches.DynamicVarTooltipClonePatch");
        if (baseLibCopy == null || ritsuCopy == null
            || !PredictionRitsuCapabilityAudit.IsReviewedPatchModule(ritsuCopy.Module))
            return false;
        MethodInfo copy = AccessTools.Method(baseLibCopy, "Copy");
        MethodInfo ritsuPostfix = AccessTools.Method(ritsuCopy, "Postfix");
        return HasAuditedSetClone()
            && HasExactPatches(AccessTools.Method(typeof(DynamicVar), "Clone"), [], [copy, ritsuPostfix])
            && !PredictionPlayerPotionCallbackAudit.IsPatched(ritsuPostfix)
            && HasExactPatches(copy,
                [AccessTools.Method(typeof(BaseLibDynamicVarCloneMetadataPatch), "Prefix")], [])
            && HasExactPatches(AccessTools.Method(typeof(DynamicVarTooltipRegistry), "CopyTo"),
                [AccessTools.Method(typeof(RitsuDynamicVarCloneMetadataPatch), "Prefix")], []);
    }

    private static bool HasExactPatches(MethodInfo? method, MethodInfo[] prefixes, MethodInfo[] postfixes)
    {
        if (method == null || prefixes.Any(patch => patch == null) || postfixes.Any(patch => patch == null))
            return false;
        Patches? patches = Harmony.GetPatchInfo(method);
        if (patches == null)
            return prefixes.Length == 0 && postfixes.Length == 0;
        return patches.Transpilers.Count == 0 && patches.Finalizers.Count == 0
            && patches.InnerPrefixes.Count == 0 && patches.InnerPostfixes.Count == 0
            && patches.Prefixes.Count == prefixes.Length && patches.Postfixes.Count == postfixes.Length
            && patches.Prefixes.All(patch => prefixes.Contains(patch.PatchMethod))
            && patches.Postfixes.All(patch => postfixes.Contains(patch.PatchMethod));
    }

    private static bool UsesUnpatchedStage(Type type, string name, Type owner)
    {
        MethodInfo? method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        if (method?.DeclaringType != owner)
            return false;
        // Harmony indexes the declaring method, not an inherited MethodInfo whose
        // ReflectedType is the concrete card type.
        method = owner.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        Patches? patches = Harmony.GetPatchInfo(method);
        return patches == null || (patches.Prefixes.Count == 0 && patches.Postfixes.Count == 0
            && !PredictionPlayerPotionCallbackAudit.HasNonPrefixPatches(patches));
    }
}
