using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver.Engine.Common;

// Root-frozen dispatch metadata for mirrors and the native keyword no-op guard.
// Domain/native listener enumeration remains complete. External and patched hooks
// always retain the original dispatch path.
internal sealed class MirroredHookListenerFilter(bool enabled)
{
    // The projection removes the complete-list capacity pass and repeated getter reads.
    // These exact native getters are field reads in the audited game DLLs. Unknown game
    // bodies or getter patches may observe those reads, so retain the complete producer.
    private static readonly Guid AuditedCardGetterMvid = new("ad562b4e-7352-4ca2-ae45-0ff44cd284bc");
    private static readonly Guid AuditedCardGetterHotfixMvid = new("101ed96a-a88b-482f-9ea5-9b8f1ad4f4fe");

    private static readonly Guid AuditedWindowsCardGetterHotfixMvid = new("9d417b39-1d40-4fc7-b993-28acdc29e151");

    // v0.115.0: HasBeenRemovedFromState, Affliction and Enchantment remain ldarg.0/ldfld/ret.
    private static readonly Guid AuditedCardGetter115 = new("28a8de2d-31d6-4d10-8f3c-1ca84787b1b3");

    internal static bool IsAuditedCardGetterModule(Guid mvid)
        => mvid == AuditedCardGetter115 || mvid == AuditedCardGetterMvid || mvid == AuditedCardGetterHotfixMvid
            || mvid == AuditedWindowsCardGetterHotfixMvid;

    private static readonly MethodInfo[] ProjectionReadMethods =
    [
        typeof(CardModel).GetProperty(nameof(CardModel.HasBeenRemovedFromState))!.GetMethod!,
        typeof(CardModel).GetProperty(nameof(CardModel.Affliction))!.GetMethod!,
        typeof(CardModel).GetProperty(nameof(CardModel.Enchantment))!.GetMethod!,
        typeof(PredictedCard).GetProperty(nameof(PredictedCard.Preview))!.GetMethod!,
        typeof(PredictedCard).GetProperty(nameof(PredictedCard.OwnerPile),
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetMethod!,
    ];

    private readonly bool _projectionReadsArePure =
        IsAuditedCardGetterModule(typeof(CardModel).Module.ModuleVersionId)
        && !ProjectionReadMethods.Any(method =>
            Harmony.GetPatchInfo(method) is { } patches && patches.Owners.Count != 0);

    internal string? CapturedPatchStamp { get; } = CaptureLivePatchStamp();

    // This filter belongs to one captured root. Only immutable runtime-type layouts
    // cross branches; receiver models remain exclusively in each returned snapshot.
    // The thread cache keeps an opaque token, never the owning filter or its root.
    internal const int SharedLayoutSets = 2048;
    internal const int SharedLayoutWays = 4;
    private const int LocalLayoutSlots = 64;
    private const int MaxSharedLayoutLength = 1024;
    private readonly object _layoutToken = new();
    [ThreadStatic] private static (object Token, MirroredHookListenerLayout Layout)[]? _localLayouts;
    private readonly MirroredHookListenerLayout?[] _sharedLayouts =
        enabled ? new MirroredHookListenerLayout?[SharedLayoutSets * SharedLayoutWays] : [];
    private readonly int[] _nextVictim = enabled ? new int[SharedLayoutSets] : [];
    private long _sharedHits;
    private long _sharedMisses;
    private long _sharedCollisions;
    private long _sharedBypasses;
    private long _listenerPrefixReuses;
    private long _listenerPrefixBuilds;
    private long _listenerSplitBuilds;
    private long _listenerWholeBuilds;
    private long _effectivePrefixReuses;
    private long _effectivePrefixBuilds;

    internal HookListenerSegmentStatistics ListenerSegmentStatistics => new(
        Volatile.Read(ref _listenerPrefixReuses), Volatile.Read(ref _listenerPrefixBuilds),
        Volatile.Read(ref _listenerSplitBuilds), Volatile.Read(ref _listenerWholeBuilds),
        Volatile.Read(ref _effectivePrefixReuses), Volatile.Read(ref _effectivePrefixBuilds));

    internal void RecordEffectivePrefix(bool reused)
    {
        if (reused) Interlocked.Increment(ref _effectivePrefixReuses);
        else Interlocked.Increment(ref _effectivePrefixBuilds);
    }

    internal void RecordListenerPrefix(bool reused)
    {
        if (reused) Interlocked.Increment(ref _listenerPrefixReuses);
        else Interlocked.Increment(ref _listenerPrefixBuilds);
    }

    internal void RecordListenerSegmentResult(bool split)
    {
        if (split) Interlocked.Increment(ref _listenerSplitBuilds);
        else Interlocked.Increment(ref _listenerWholeBuilds);
    }

    internal HookLayoutCacheStatistics Statistics => new(
        Volatile.Read(ref _sharedHits), Volatile.Read(ref _sharedMisses),
        Volatile.Read(ref _sharedCollisions), Volatile.Read(ref _sharedBypasses));

    private static readonly Dictionary<string, MirroredHookMask> HookNames = new()
    {
        [nameof(AbstractModel.AfterAttack)] = MirroredHookMask.AfterAttack,
        [nameof(AbstractModel.AfterAutoPostPlayPhaseEntered)] = MirroredHookMask.AfterAutoPostPlayPhaseEntered,
        [nameof(AbstractModel.AfterBlockBroken)] = MirroredHookMask.AfterBlockBroken,
        [nameof(AbstractModel.AfterBlockGained)] = MirroredHookMask.AfterBlockGained,
        [nameof(AbstractModel.AfterCardDiscarded)] = MirroredHookMask.AfterCardDiscarded,
        [nameof(AbstractModel.AfterCardDrawn)] = MirroredHookMask.AfterCardDrawn,
        [nameof(AbstractModel.AfterCardDrawnEarly)] = MirroredHookMask.AfterCardDrawnEarly,
        [nameof(AbstractModel.AfterCardExhausted)] = MirroredHookMask.AfterCardExhausted,
        [nameof(AbstractModel.AfterCardGeneratedForCombat)] = MirroredHookMask.AfterCardGeneratedForCombat,
        [nameof(AbstractModel.AfterCardPlayed)] = MirroredHookMask.AfterCardPlayed,
        [nameof(AbstractModel.AfterCardPlayedLate)] = MirroredHookMask.AfterCardPlayedLate,
        [nameof(AbstractModel.AfterCurrentHpChanged)] = MirroredHookMask.AfterCurrentHpChanged,
        [nameof(AbstractModel.AfterDamageGiven)] = MirroredHookMask.AfterDamageGiven,
        [nameof(AbstractModel.AfterDamageReceived)] = MirroredHookMask.AfterDamageReceived,
        [nameof(AbstractModel.AfterDamageReceivedLate)] = MirroredHookMask.AfterDamageReceivedLate,
        [nameof(AbstractModel.AfterDeath)] = MirroredHookMask.AfterDeath,
        [nameof(AbstractModel.AfterEnergyReset)] = MirroredHookMask.AfterEnergyReset,
        // A shared bit conservatively retains any receiver of the gold callback family.
        // Exact registries still distinguish each method; unrelated default calls are no-ops.
        [nameof(AbstractModel.ModifyGoldGained)] = MirroredHookMask.GoldCallbacks,
        [nameof(AbstractModel.AfterModifyingGoldGained)] = MirroredHookMask.GoldCallbacks,
        [nameof(AbstractModel.AfterGoldGained)] = MirroredHookMask.GoldCallbacks,
        // The final bit groups low-frequency callbacks. Registries distinguish the
        // exact methods; sharing participation retains each receiver in native order.
        [nameof(AbstractModel.ShouldTakeExtraTurn)] = MirroredHookMask.ExtraTurnCallbacks,
        [nameof(AbstractModel.ShouldTakeExtraTurnEarly)] = MirroredHookMask.ExtraTurnCallbacks,
        [nameof(AbstractModel.AfterTakingExtraTurn)] = MirroredHookMask.ExtraTurnCallbacks,
        [nameof(AbstractModel.AfterArrowShot)] = MirroredHookMask.AdditionalCallbacks,
        [nameof(AbstractModel.BeforeHandDraw)] = MirroredHookMask.AdditionalCallbacks,
        [nameof(AbstractModel.AfterCreatureAddedToCombat)] = MirroredHookMask.AdditionalCallbacks,
        [nameof(AbstractModel.AfterArrowImpaled)] = MirroredHookMask.AdditionalCallbacks,
        [nameof(AbstractModel.AfterArrowDislodged)] = MirroredHookMask.AdditionalCallbacks,
        [nameof(AbstractModel.ModifyPreBlockDamageTarget)] = MirroredHookMask.AdditionalCallbacks,
        [nameof(AbstractModel.ModifyUnblockedDamageTarget)] = MirroredHookMask.AdditionalCallbacks,
        [nameof(AbstractModel.AfterModifyingHpLostBeforeOsty)] = MirroredHookMask.AdditionalCallbacks,
        [nameof(AbstractModel.ModifyDamageMultiplicativeLate)] = MirroredHookMask.AdditionalCallbacks,
        [nameof(AbstractModel.AfterModifyingBlockAmount)] = MirroredHookMask.AfterModifyingBlockAmount,
        [nameof(AbstractModel.AfterModifyingCardPlayCount)] = MirroredHookMask.AfterModifyingCardPlayCount,
        [nameof(AbstractModel.AfterModifyingCardPlayResultLocation)] = MirroredHookMask.AfterModifyingCardPlayResultLocation,
        [nameof(AbstractModel.AfterModifyingHpLostAfterOsty)] = MirroredHookMask.AfterModifyingHpLostAfterOsty,
        [nameof(AbstractModel.AfterOrbChanneled)] = MirroredHookMask.AfterOrbChanneled,
        [nameof(AbstractModel.AfterOrbEvoked)] = MirroredHookMask.AfterOrbEvoked,
        [nameof(AbstractModel.AfterPreventingDeath)] = MirroredHookMask.AfterPreventingDeath,
        [nameof(AbstractModel.AfterShuffle)] = MirroredHookMask.AfterShuffle,
        [nameof(AbstractModel.BeforeSideTurnStart)] = MirroredHookMask.BeforeSideTurnStart,
        [nameof(AbstractModel.AfterPlayerTurnStartEarly)] = MirroredHookMask.AfterPlayerTurnStartEarly,
        [nameof(AbstractModel.AfterPlayerTurnStart)] = MirroredHookMask.AfterPlayerTurnStart,
        [nameof(AbstractModel.AfterPlayerTurnStartLate)] = MirroredHookMask.AfterPlayerTurnStartLate,
        [nameof(AbstractModel.AfterSideTurnEndLate)] = MirroredHookMask.AfterSideTurnEndLate,
        [nameof(AbstractModel.AfterStarsGained)] = MirroredHookMask.AfterStarsGained,
        [nameof(AbstractModel.BeforeAttack)] = MirroredHookMask.BeforeAttack,
        [nameof(AbstractModel.BeforeBlockGained)] = MirroredHookMask.BeforeBlockGained,
        [nameof(AbstractModel.BeforeCardPlayed)] = MirroredHookMask.BeforeCardPlayed,
        [nameof(AbstractModel.BeforeDamageReceived)] = MirroredHookMask.BeforeDamageReceived,
        [nameof(AbstractModel.BeforeDeath)] = MirroredHookMask.BeforeDeath,
        [nameof(AbstractModel.BeforeSideTurnEnd)] = MirroredHookMask.BeforeSideTurnEnd,
        [nameof(AbstractModel.BeforeSideTurnEndEarly)] = MirroredHookMask.BeforeSideTurnEndEarly,
        [nameof(AbstractModel.BeforeSideTurnEndVeryEarly)] = MirroredHookMask.BeforeSideTurnEndVeryEarly,
        [nameof(AbstractModel.ModifyAttackHitCount)] = MirroredHookMask.ModifyAttackHitCount,
        [nameof(AbstractModel.ModifyBlockAdditive)] = MirroredHookMask.ModifyBlockAdditive,
        [nameof(AbstractModel.ModifyBlockMultiplicative)] = MirroredHookMask.ModifyBlockMultiplicative,
        [nameof(AbstractModel.ModifyCardPlayCount)] = MirroredHookMask.ModifyCardPlayCount,
        [nameof(AbstractModel.ModifyCardPlayResultLocation)] = MirroredHookMask.ModifyCardPlayResultLocation,
        [nameof(AbstractModel.ModifyDamageAdditive)] = MirroredHookMask.ModifyDamageAdditive,
        [nameof(AbstractModel.ModifyDamageCap)] = MirroredHookMask.ModifyDamageCap,
        [nameof(AbstractModel.ModifyDamageMultiplicative)] = MirroredHookMask.ModifyDamageMultiplicative,
        [nameof(AbstractModel.ModifyHpLostAfterOsty)] = MirroredHookMask.ModifyHpLostAfterOsty,
        [nameof(AbstractModel.ModifyHpLostAfterOstyLate)] = MirroredHookMask.ModifyHpLostAfterOstyLate,
        [nameof(AbstractModel.ModifyHpLostBeforeOsty)] = MirroredHookMask.ModifyHpLostBeforeOsty,
        [nameof(AbstractModel.ModifyHpLostBeforeOstyLate)] = MirroredHookMask.ModifyHpLostBeforeOstyLate,
        [nameof(AbstractModel.ModifyOrbPassiveTriggerCounts)] = MirroredHookMask.ModifyOrbPassiveTriggerCounts,
        [nameof(AbstractModel.ModifyOrbValue)] = MirroredHookMask.ModifyOrbValue,
        [nameof(AbstractModel.ModifyShuffleOrder)] = MirroredHookMask.ModifyShuffleOrder,
        [nameof(AbstractModel.ShouldDie)] = MirroredHookMask.ShouldDie,
        [nameof(AbstractModel.ShouldDieLate)] = MirroredHookMask.ShouldDieLate,
        [nameof(AbstractModel.ShouldDraw)] = MirroredHookMask.ShouldDraw,
        [nameof(AbstractModel.ShouldPlay)] = MirroredHookMask.ShouldPlay,
        [nameof(AbstractModel.TryModifyEnergyCostInCombat)] = MirroredHookMask.TryModifyEnergyCostInCombat,
        [nameof(AbstractModel.TryModifyEnergyCostInCombatLate)] = MirroredHookMask.TryModifyEnergyCostInCombatLate,
        [nameof(AbstractModel.TryModifyStarCost)] = MirroredHookMask.TryModifyStarCost,
        [nameof(AbstractModel.TryModifyKeywordsInCombat)] = MirroredHookMask.TryModifyKeywordsInCombat,
    };
    private static readonly MethodInfo[] BaseHooks = typeof(AbstractModel)
        .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
        .Where(method => HookNames.ContainsKey(method.Name))
        .ToArray();
    private static readonly ConditionalWeakTable<Type, Participation> TypeParticipation = new();
    private static readonly MethodInfo NativeKeywordHook = typeof(Hook)
        .GetMethod(nameof(Hook.ModifyKeywordsInCombat))!;

    // Re-read the patch table for every captured root, as with the OnPlay patch audit.
    // The immutable decision is shared by its forks; no model or live state is cached.
    internal static MirroredHookListenerFilter Capture()
        => new(!BaseHooks.Append(NativeKeywordHook).Any(method =>
            Harmony.GetPatchInfo(method) is { } patches && patches.Owners.Count != 0
            && !IsKeywordQueryScope(method, patches)));

    // The audited transpiler only scopes the existing listener enumeration by query ID.
    // Use the same proof for dispatch and continuation identity: a native replay worker
    // has no RitsuLib patches. Never exempt a second patch or a modified transpiler.
    private static bool IsKeywordQueryScope(MethodInfo method, Patches patches)
        => method == NativeKeywordHook && IsAuditedCardGetterModule(method.Module.ModuleVersionId) && patches is
            {
                Prefixes.Count: 0, Postfixes.Count: 0, Transpilers.Count: 1, Finalizers.Count: 0,
                InnerPrefixes.Count: 0, InnerPostfixes.Count: 0
            }
            && PredictionPlayerPotionCallbackAudit.IsReviewedRitsuPatch(patches.Transpilers[0],
                "STS2RitsuLib.Performance.Patches.HookListenerIndexPatches+HookMethodQueryScopePatch", "Transpiler");

    internal static string? CaptureLivePatchStamp()
    {
        StringBuilder? text = null;
        foreach (MethodInfo method in BaseHooks.Append(NativeKeywordHook).Concat(ProjectionReadMethods))
        {
            if (Harmony.GetPatchInfo(method) is not { } patches || patches.Owners.Count == 0
                || IsKeywordQueryScope(method, patches))
                continue;
            text ??= new StringBuilder();
            text.Append(method.DeclaringType?.FullName).Append('.').Append(method.Name).Append('=');
            AppendPatchGroup(text, 'P', patches.Prefixes);
            AppendPatchGroup(text, 'X', patches.Postfixes);
            AppendPatchGroup(text, 'T', patches.Transpilers);
            AppendPatchGroup(text, 'F', patches.Finalizers);
            AppendPatchGroup(text, 'p', patches.InnerPrefixes);
            AppendPatchGroup(text, 'x', patches.InnerPostfixes);
            text.Append(';');
        }
        return text is null
            ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static void AppendPatchGroup(StringBuilder text, char kind, IEnumerable<Patch> group)
    {
        foreach (Patch patch in group
                     .OrderBy(static patch => patch.priority)
                     .ThenBy(static patch => patch.owner, StringComparer.Ordinal))
        {
            text.Append(kind).Append(':').Append(patch.owner).Append(':')
                .Append(patch.PatchMethod.DeclaringType?.FullName).Append('.')
                .Append(patch.PatchMethod.Name).Append(',');
        }
    }

    internal bool CanProjectReceivers => enabled && _projectionReadsArePure;

    internal bool HasMirroredCallbacks(AbstractModel receiver)
        => !enabled || MaskFor(receiver.GetType()) != 0;

    internal void VerifyProjectedReceivers(
        IReadOnlyList<AbstractModel> complete,
        IReadOnlyList<AbstractModel> projected)
    {
        int next = 0;
        for (int index = 0; index < complete.Count; index++)
        {
            AbstractModel receiver = complete[index];
            if (!HasMirroredCallbacks(receiver))
                continue;
            while (next < projected.Count && !HasMirroredCallbacks(projected[next]))
                next++;
            if (next == projected.Count || !ReferenceEquals(receiver, projected[next++]))
                throw new InvalidOperationException("Projected hook receivers changed identity or order.");
        }
        while (next < projected.Count && !HasMirroredCallbacks(projected[next]))
            next++;
        if (next != projected.Count)
            throw new InvalidOperationException("Projected hook receivers added an unexpected listener.");
    }

    internal IReadOnlyList<AbstractModel> Filter(
        IReadOnlyList<AbstractModel> source,
        ref MirroredHookListenerLayout? layout)
    {
        if (!enabled || source.Count == 0)
        {
            Interlocked.Increment(ref _sharedBypasses);
            return source;
        }
        // Only runtime types determine participation. The layout has no model references
        // and can survive model remapping, value changes and Fork without copying.
        if (layout is null || !layout.Matches(source))
        {
            if (source.Count > MaxSharedLayoutLength)
            {
                Interlocked.Increment(ref _sharedBypasses);
                layout = BuildLayout(source, 0);
            }
            // Changing one Power must not expel an otherwise identical card order.
            // Cache each physical segment, never the cross product of the two.
            else if (source is ISegmentedModelList { Prefix.Count: > 0, Suffix.Count: > 0 } parts)
                layout = new(GetLayout(parts.Prefix), GetLayout(parts.Suffix));
            else
                layout = GetLayout(source);
        }
        return layout.HasAny(MirroredHookMask.All)
            ? new MirroredHookListenerSnapshot(source, layout)
            : Array.Empty<AbstractModel>();
    }

    internal static uint LayoutHash(IReadOnlyList<AbstractModel> source)
    {
        uint hash = unchecked((uint)source.Count);
        for (int index = 0; index < source.Count; index++)
            hash = unchecked(hash * 16777619u ^ (uint)RuntimeHelpers.GetHashCode(source[index].GetType()));
        return hash ^ (hash >> 16);
    }

    private MirroredHookListenerLayout GetLayout(IReadOnlyList<AbstractModel> source)
    {
        uint hash = LayoutHash(source);
        var cache = _localLayouts ??= new (object, MirroredHookListenerLayout)[LocalLayoutSlots];
        ref var local = ref cache[(hash >> 16) & (LocalLayoutSlots - 1)];
        // Use different hash bits in each level. Both require the full type sequence,
        // even if an unrelated layout has the same 32-bit hash.
        if (ReferenceEquals(local.Token, _layoutToken) && local.Layout.Hash == hash && local.Layout.Matches(source))
        {
            Interlocked.Increment(ref _sharedHits);
            return local.Layout;
        }
        int set = (int)(hash & (SharedLayoutSets - 1));
        int first = set * SharedLayoutWays;
        MirroredHookListenerLayout? created = null;
        for (int slot = first; slot < first + SharedLayoutWays; slot++)
        {
            MirroredHookListenerLayout? shared = Volatile.Read(ref _sharedLayouts[slot]);
            if (shared == null)
            {
                created ??= BuildLayout(source, hash);
                shared = Interlocked.CompareExchange(ref _sharedLayouts[slot], created, null);
                if (shared == null)
                {
                    Interlocked.Increment(ref _sharedMisses);
                    local = (_layoutToken, created);
                    return created;
                }
            }
            if (shared.Hash == hash && shared.Matches(source))
            {
                Interlocked.Increment(ref _sharedHits);
                local = (_layoutToken, shared);
                return shared;
            }
        }
        // Full set. Racing replacements can only affect reuse, never receiver identity.
        created ??= BuildLayout(source, hash);
        int victim = (Interlocked.Increment(ref _nextVictim[set]) - 1) & (SharedLayoutWays - 1);
        Volatile.Write(ref _sharedLayouts[first + victim], created);
        Interlocked.Increment(ref _sharedMisses);
        Interlocked.Increment(ref _sharedCollisions);
        local = (_layoutToken, created);
        return created;
    }

    private static MirroredHookListenerLayout BuildLayout(IReadOnlyList<AbstractModel> source, uint hash)
    {
        var entries = new MirroredHookListenerLayout.Entry[source.Count];
        MirroredHookMask combined = 0;
        for (int index = 0; index < source.Count; index++)
        {
            Type type = source[index].GetType();
            MirroredHookMask mask = MaskFor(type);
            entries[index] = new(type, mask);
            combined |= mask;
        }
        return new(entries, combined, hash);
    }

    internal IReadOnlyList<AbstractModel> Filter(IReadOnlyList<AbstractModel> source)
    {
        MirroredHookListenerLayout? layout = null;
        return Filter(source, ref layout);
    }

    private static MirroredHookMask MaskFor(Type type)
        => TypeParticipation.GetValue(type, static value => new Participation(Participates(value))).Mask;

    private static MirroredHookMask Participates(Type type)
    {
        if (type.Assembly != typeof(AbstractModel).Assembly || type.Assembly.IsDynamic)
            return MirroredHookMask.All;
        MirroredHookMask result = 0;
        foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public))
        {
            if (method.DeclaringType != typeof(AbstractModel)
                && HookNames.TryGetValue(method.Name, out MirroredHookMask mask)
                && method.GetBaseDefinition().DeclaringType == typeof(AbstractModel))
                result |= mask;
        }
        return result;
    }

    private sealed record Participation(MirroredHookMask Mask);
}

internal readonly record struct HookLayoutCacheStatistics(
    long Hits, long Misses, long Collisions, long Bypasses);

internal readonly record struct HookListenerSegmentStatistics(
    long PrefixReuses, long PrefixBuilds, long SplitBuilds, long WholeBuilds,
    long EffectivePrefixReuses, long EffectivePrefixBuilds);

[Flags]
internal enum MirroredHookMask : ulong
{
    AfterAttack = 1UL << 0,
    AfterAutoPostPlayPhaseEntered = 1UL << 1,
    AfterBlockBroken = 1UL << 2,
    AfterBlockGained = 1UL << 3,
    AfterCardDiscarded = 1UL << 4,
    AfterCardDrawn = 1UL << 5,
    AfterCardDrawnEarly = 1UL << 6,
    AfterCardExhausted = 1UL << 7,
    AfterCardGeneratedForCombat = 1UL << 8,
    AfterCardPlayed = 1UL << 9,
    AfterCardPlayedLate = 1UL << 10,
    AfterCurrentHpChanged = 1UL << 11,
    AfterDamageGiven = 1UL << 12,
    AfterDamageReceived = 1UL << 13,
    AfterDamageReceivedLate = 1UL << 14,
    AfterDeath = 1UL << 15,
    AfterModifyingBlockAmount = 1UL << 16,
    AfterModifyingCardPlayCount = 1UL << 17,
    AfterModifyingCardPlayResultLocation = 1UL << 18,
    AfterModifyingHpLostAfterOsty = 1UL << 19,
    AfterOrbChanneled = 1UL << 20,
    AfterOrbEvoked = 1UL << 21,
    AfterPreventingDeath = 1UL << 22,
    AfterShuffle = 1UL << 23,
    AfterStarsGained = 1UL << 24,
    BeforeAttack = 1UL << 25,
    BeforeBlockGained = 1UL << 26,
    BeforeCardPlayed = 1UL << 27,
    BeforeDamageReceived = 1UL << 28,
    BeforeDeath = 1UL << 29,
    BeforeSideTurnEnd = 1UL << 30,
    BeforeSideTurnEndEarly = 1UL << 31,
    BeforeSideTurnEndVeryEarly = 1UL << 32,
    ModifyAttackHitCount = 1UL << 33,
    ModifyBlockAdditive = 1UL << 34,
    ModifyBlockMultiplicative = 1UL << 35,
    ModifyCardPlayCount = 1UL << 36,
    ModifyCardPlayResultLocation = 1UL << 37,
    ModifyDamageAdditive = 1UL << 38,
    ModifyDamageCap = 1UL << 39,
    ModifyDamageMultiplicative = 1UL << 40,
    ModifyHpLostAfterOsty = 1UL << 41,
    ModifyHpLostAfterOstyLate = 1UL << 42,
    ModifyHpLostBeforeOsty = 1UL << 43,
    ModifyHpLostBeforeOstyLate = 1UL << 44,
    ModifyOrbPassiveTriggerCounts = 1UL << 45,
    ModifyShuffleOrder = 1UL << 46,
    ShouldDie = 1UL << 47,
    ShouldDieLate = 1UL << 48,
    ShouldDraw = 1UL << 49,
    ShouldPlay = 1UL << 50,
    TryModifyEnergyCostInCombat = 1UL << 51,
    TryModifyEnergyCostInCombatLate = 1UL << 52,
    TryModifyStarCost = 1UL << 53,
    TryModifyKeywordsInCombat = 1UL << 54,
    AfterSideTurnEndLate = 1UL << 55,
    AfterEnergyReset = 1UL << 56,
    BeforeSideTurnStart = 1UL << 57,
    AfterPlayerTurnStartEarly = 1UL << 58,
    AfterPlayerTurnStart = 1UL << 59,
    AfterPlayerTurnStartLate = 1UL << 60,
    ModifyOrbValue = 1UL << 61,
    GoldCallbacks = 1UL << 62,
    AdditionalCallbacks = 1UL << 63,
    ExtraTurnCallbacks = AdditionalCallbacks,
    All = ulong.MaxValue,
}

// Immutable type metadata, shared across forks. It never retains any combat models.
internal sealed class MirroredHookListenerLayout
{
    private readonly MirroredHookMask _combined;
    internal uint Hash { get; }
    internal readonly record struct Entry(Type Type, MirroredHookMask Mask);
    internal readonly struct EntryView(Entry[] prefix, Entry[] suffix)
    {
        internal readonly Entry[] Prefix = prefix;
        internal readonly Entry[] Suffix = suffix;
        internal int Length => Prefix.Length + Suffix.Length;
        internal ref readonly Entry this[int i] => ref (i < Prefix.Length ? ref Prefix[i] : ref Suffix[i - Prefix.Length]);
    }
    internal readonly EntryView Entries;

    internal MirroredHookListenerLayout(Entry[] entries, MirroredHookMask combined, uint hash)
        => (Entries, _combined, Hash) = (new EntryView(entries, []), combined, hash);

    // Only flat leaves are stored in either cache. This view keeps their native
    // order without copying entries or retaining any branch receivers.
    internal MirroredHookListenerLayout(MirroredHookListenerLayout first, MirroredHookListenerLayout second)
    {
        Debug.Assert(first.Entries.Suffix.Length == 0 && second.Entries.Suffix.Length == 0);
        Entries = new(first.Entries.Prefix, second.Entries.Prefix);
        _combined = first._combined | second._combined;
    }

    internal bool HasAny(MirroredHookMask mask) => (_combined & mask) != 0;
    internal bool Matches(IReadOnlyList<AbstractModel> source)
    {
        if (source.Count != Entries.Length) return false;
        if (Entries.Suffix.Length == 0) return SameTypes(Entries.Prefix, source);
        return source is ISegmentedModelList parts &&
            SameTypes(Entries.Prefix, parts.Prefix) && SameTypes(Entries.Suffix, parts.Suffix);
    }

    private static bool SameTypes(Entry[] entries, IReadOnlyList<AbstractModel> source)
    {
        if (entries.Length != source.Count) return false;
        for (int index = 0; index < entries.Length; index++)
            if (source[index].GetType() != entries[index].Type)
                return false;
        return true;
    }
}

// The original complete listener sequence plus its type-only dispatch layout.
// Model identity and order come exclusively from the branch's native snapshot.
internal sealed class MirroredHookListenerSnapshot(
    IReadOnlyList<AbstractModel> source,
    MirroredHookListenerLayout layout) : IReadOnlyList<AbstractModel>
{
    internal MirroredHookListenerLayout Layout { get; } = layout;
    internal bool HasAny(MirroredHookMask mask) => Layout.HasAny(mask);
    public int Count => source.Count;
    public AbstractModel this[int index] => source[index];
    public IEnumerator<AbstractModel> GetEnumerator() => source.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
