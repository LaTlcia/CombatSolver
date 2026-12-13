using System.Reflection;
using System.Runtime.CompilerServices;
using CombatSolver.Engine.Common;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using STS2RitsuLib;
using STS2RitsuLib.Cards;
using STS2RitsuLib.Combat.Healing;
using STS2RitsuLib.Combat.PlayerResources;
using STS2RitsuLib.Combat.SecondaryResources;

namespace CombatSolver;

// These gameplay listeners are independent of ModHelper subscribers. Read only
// the published snapshots at root capture, never invoke a registered listener.
internal static class PredictionRitsuHealingAudit
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly MethodInfo? Heal = typeof(CreatureCmd).GetMethod(nameof(CreatureCmd.Heal), Static,
        null, [typeof(Creature), typeof(decimal), typeof(bool)], null);
    private static readonly MethodInfo? Prefix = typeof(HealHook).Assembly
        .GetType("STS2RitsuLib.Combat.Healing.Patches.CreatureCmdHealHookPatch")?
        .GetMethod("Prefix", Static, null, [typeof(Creature), typeof(decimal).MakeByRefType(), typeof(bool)], null);

    // Only the outer Heal method has an allowed prefix. Creature writes and
    // notifications below these commands are checked by PredictionHealthCallbackAudit.
    private static readonly MethodInfo?[] HealingMethods =
    [
        Heal?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType.GetMethod("MoveNext", Instance),
        Prefix,
        typeof(HealHook).GetMethod(nameof(HealHook.ModifyAmount), Static),
        typeof(HealHook).GetMethod("ApplyAdditive", Static),
        typeof(HealHook).GetMethod("ApplyMultiplicative", Static),
        typeof(HealHook).GetMethod("ApplyLate", Static),
        typeof(CreatureCmd).GetMethod(nameof(CreatureCmd.GainMaxHp), Static),
        typeof(CreatureCmd).GetMethod(nameof(CreatureCmd.SetCurrentHp), Static),
        typeof(CreatureCmd).GetMethod(nameof(CreatureCmd.SetMaxHp), Static),
        typeof(CreatureCmd).GetMethod("SetMaxAndCurrentHp", Static),
    ];

    private sealed class ListenerRegistry(string reason, string description, FieldInfo? registryField)
    {
        internal ListenerRegistry(Type hook, string reason, string description)
            : this(reason, description, hook.GetField("GlobalListeners", Static)) { }

        private readonly MethodInfo? _snapshot = registryField?.FieldType
            .GetMethod("Snapshot", Instance, null, Type.EmptyTypes, null);

        internal string? Rejection(bool validate)
        {
            if (_snapshot == null || PredictionPlayerPotionCallbackAudit.IsPatched(_snapshot)
                || registryField?.GetValue(null) is not { } registry
                || _snapshot.Invoke(registry, null) is not Array snapshot)
                return reason + "-layout";
            if (snapshot.Length == 0)
                return null;
            if (validate)
                throw new PredictionUnsupportedException(
                    $"Unsupported RitsuLib global {description} listener; its effects are not mirrored.");
            return reason + "-listener";
        }
    }

    private static readonly ListenerRegistry[] Registries =
    [
        new(typeof(HealHook), "ritsu-heal", "healing"),
        new(typeof(CardOnPlayHook), "ritsu-card", "card OnPlay"),
        new(typeof(PlayerResourceHook), "ritsu-player-resource", "player resource"),
        new(typeof(SecondaryResourceHook), "ritsu-secondary-resource", "secondary resource"),
    ];

    // Only events reachable between the frozen root and combat settlement.
    // Query the published topic table instead of constructing every generic
    // dispatch method for each root. Registration can leave empty topics behind.
    // 0.6.21 replay buffers and one-shot subscriptions still publish observers
    // or wrapped handlers in these two tables until the subscription is disposed.
    private static readonly FieldInfo? Observers = typeof(RitsuLibFramework).GetField("_lifecycleObservers", Static);
    private static readonly FieldInfo? Topics = typeof(RitsuLibFramework).GetField("LifecycleTopics", Static);
    private static readonly Type[] CombatEvents =
    [
        typeof(CurrentHpChangedEvent), typeof(CreatureDyingEvent), typeof(CreatureDiedEvent),
        typeof(CreatureAddedToCombatEvent), typeof(SummonedEvent), typeof(AttackStartingEvent),
        typeof(AttackEndedEvent), typeof(BlockGainingEvent), typeof(BlockGainedEvent),
        typeof(BlockBrokenEvent), typeof(BlockClearedEvent), typeof(CardPlayingEvent),
        typeof(CardPlayedEvent), typeof(CardAutoPlayingEvent), typeof(CardEnteredCombatEvent),
        typeof(CardGeneratedForCombatEvent), typeof(CardRemovingEvent), typeof(CardMovedBetweenPilesEvent),
        typeof(CardDrawnEvent), typeof(CardDiscardedEvent), typeof(CardExhaustedEvent),
        typeof(BeforeFlushEvent), typeof(CardsFlushedEvent), typeof(HandDrawingEvent),
        typeof(HandEmptiedEvent), typeof(ShuffledEvent), typeof(EnergyGainedEvent),
        typeof(EnergyResetEvent), typeof(EnergySpentEvent), typeof(StarsGainedEvent),
        typeof(StarsSpentEvent), typeof(PotionUsingEvent), typeof(PotionUsedEvent),
        typeof(PotionProcuredEvent), typeof(PotionDiscardedEvent), typeof(GoldGainedEvent),
        typeof(GoldLostEvent), typeof(RelicObtainedEvent), typeof(RelicRemovedEvent),
        typeof(ExtraTurnTakenEvent), typeof(SideTurnEndingEvent), typeof(SideTurnEndedEvent),
        typeof(SideTurnStartingEvent), typeof(SideTurnStartedEvent), typeof(PlayerTurnStartedEvent),
    ];

    private static string? LifecycleRejection()
    {
        if (Observers?.GetValue(null) is not Array observers ||
            Topics?.GetValue(null) is not System.Collections.Concurrent.ConcurrentDictionary<Type, object> topics)
            return "ritsu-lifecycle-layout";
        if (observers.Length != 0) return "ritsu-lifecycle-listener";
        foreach (Type type in CombatEvents)
        {
            if (!topics.TryGetValue(type, out object? topic)) continue;
            if (topic.GetType().GetField("_handlers", Instance)?.GetValue(topic) is not Array handlers)
                return "ritsu-lifecycle-layout";
            if (handlers.Length != 0) return "ritsu-lifecycle-listener";
        }
        return null;
    }

    internal static bool IsAuditedRuntimeMvid(Guid mvid)
        => PredictionRitsuCapabilityAudit.IsAuditedRuntimeMvid(mvid);

    internal static string? CaptureHealingRejection(Guid? runtimeMvidOverrideForTest = null, bool exactEndgame = false)
    {
        Guid runtime = runtimeMvidOverrideForTest ?? typeof(HealHook).Module.ModuleVersionId;
        if (exactEndgame ? ExactEndgameHost.ReviewedSharedModule(runtime) == null : !IsAuditedRuntimeMvid(runtime))
            return "ritsu-heal-version";
        if (Heal == null || Prefix == null)
            return "ritsu-heal-layout";
        if (Harmony.GetPatchInfo(Heal) is { } patches
            && (PredictionPlayerPotionCallbackAudit.HasNonPrefixPatches(patches)
                || patches.Prefixes.Count > 1
                || patches.Prefixes.Count == 1 && patches.Prefixes[0].PatchMethod != Prefix))
            return "ritsu-heal-patch";
        foreach (MethodInfo? method in HealingMethods)
        {
            if (method == null)
                return "ritsu-heal-layout";
            if (PredictionPlayerPotionCallbackAudit.IsPatched(method))
                return "ritsu-heal-patch";
        }
        foreach (var registry in Registries)
            if (registry.Rejection(validate: false) is { } rejection)
                return rejection;
        return PredictionRitsuCapabilityAudit.UsesDirectRegistry(runtime) ? LifecycleRejection() : null;
    }

    // Called only while logging a freshly captured root. Keep the certificate
    // rejection stable and never execute a patch to discover its owner.
    internal static string DescribeHealingPatches(string? rejection)
    {
        if (rejection != "ritsu-heal-patch") return "";
        List<string> entries = [];
        Inspect(Heal);
        foreach (var method in HealingMethods)
        {
            Inspect(method);
            Inspect(method?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType.GetMethod("MoveNext", Instance));
        }
        return $" ritsu_heal_patches=[{string.Join(" | ", entries)}]";

        void Inspect(MethodInfo? target)
        {
            if (target == null || Harmony.GetPatchInfo(target) is not { } patches) return;
            bool allowed = target == Heal;
            Add("Prefix", patches.Prefixes);
            Add("Postfix", patches.Postfixes);
            Add("Transpiler", patches.Transpilers);
            Add("Finalizer", patches.Finalizers);
            Add("InnerPrefix", patches.InnerPrefixes);
            Add("InnerPostfix", patches.InnerPostfixes);

            void Add(string kind, IEnumerable<Patch> group)
            {
                foreach (var patch in group)
                {
                    var hook = patch.PatchMethod;
                    if (allowed && kind == "Prefix" && hook == Prefix) { allowed = false; continue; }
                    entries.Add($"target={target.DeclaringType?.FullName}.{target.Name} kind={kind} " +
                        $"owner={Uri.EscapeDataString(patch.owner)} assembly={hook.Module.Assembly.GetName().Name} " +
                        $"patch={hook.DeclaringType?.FullName}.{hook.Name}");
                }
            }
        }
    }

    internal static void ValidateGlobalListeners()
    {
        foreach (var registry in Registries)
            registry.Rejection(validate: true);
    }
}
