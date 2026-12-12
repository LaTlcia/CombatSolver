using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Models;
using CombatSolver.Engine.Common;
using STS2RitsuLib.Models.Capabilities;

namespace CombatSolver;

// Native models can carry external behavior without changing their CLR type or
// ModHelper subscriber lists. Check the published hosts, including canonical
// future sources, before cloning. Unaudited Ritsu versions only revoke finite
// healing certificates; concrete unmirrored capabilities or defaults still fail.
internal static class PredictionRitsuCapabilityAudit
{
    // Finite healing and the closed endgame are independently reviewed.
    internal static readonly Guid AuditedRuntimeMvid0621 = new("c07166b2-49ce-47b4-a557-66da00a8fe65");
    private static readonly Guid AuditedSharedMvid0621 = new("7b832761-3cec-4ba2-b803-720c6f1fc0a0");
    internal static readonly Guid AuditedRuntimeMvid0619 = new("4a93bb17-0e01-4cc5-8e2e-d3d206a9d4f0");
    private static readonly Guid AuditedSharedMvid0619 = new("8398c166-15c1-4171-8000-5200ac98fe21");
    private static readonly Guid AuditedRuntimeMvid0614 = new("387ddce6-a82c-4ac1-9665-bc4799859e10");
    private static readonly Guid AuditedSharedMvid0614 = new("26f9c040-0f11-41dc-8031-633ea5598f41");
    private static readonly Guid AuditedRuntimeMvid0606 = new("f7f18a36-8ebb-4db2-b1ea-7bd340579646");
    private static readonly Guid AuditedSharedMvid0606 = new("67c05374-6f96-4bbc-831c-5313d1cc0fd1");

    private sealed record Metadata(FieldInfo Collections, FieldInfo? Table,
        PropertyInfo EntryValue, FieldInfo? BoxValue, FieldInfo Capabilities, FieldInfo UnknownEntries,
        FieldInfo Modifiers, FieldInfo ModifierLock)
    {
        // 0.6.19 and 0.6.21 store sets directly. Earlier builds wrap both table and entries.
        internal IEnumerable? Entries()
        {
            var host = Collections.GetValue(null);
            return (Table == null || host == null ? host : Table.GetValue(host)) as IEnumerable;
        }

        internal object? Value(object entry)
        {
            var box = EntryValue.GetValue(entry);
            return BoxValue == null || box == null ? box : BoxValue.GetValue(box);
        }
    }

    private static readonly Lazy<Metadata?> AuditedMetadata = new(TryCaptureMetadata);

    internal static bool IsAuditedRuntimeMvid(Guid mvid)
        => ReviewedSharedModule(mvid) is { } expected
            && (!UsesDirectRegistry(mvid) || typeof(STS2RitsuLib.Const).Module.ModuleVersionId == expected);

    internal static bool UsesDirectRegistry(Guid mvid)
        => mvid == AuditedRuntimeMvid0619 || mvid == AuditedRuntimeMvid0621;

    // Harmony may also see another copy in a different assembly load context.
    // Only accept the runtime whose registries and metadata we actually inspect.
    internal static bool IsReviewedPatchModule(Module module)
        => module == typeof(ModelCapabilities).Module && UsesDirectRegistry(module.ModuleVersionId)
            && IsAuditedRuntimeMvid(module.ModuleVersionId);

    private static Guid? ReviewedSharedModule(Guid runtime)
        => runtime == AuditedRuntimeMvid0621
            && typeof(AbstractModel).Module.ModuleVersionId == PredictionPlayerPotionCallbackAudit.AuditedGameMvid01150
                ? AuditedSharedMvid0621
            : runtime == AuditedRuntimeMvid0619 ? AuditedSharedMvid0619
            : runtime == AuditedRuntimeMvid0614 ? AuditedSharedMvid0614
            : runtime == AuditedRuntimeMvid0606 ? AuditedSharedMvid0606 : null;

    internal static string? CaptureHealingRejection(
        Guid? runtimeMvidOverrideForTest = null,
        Guid? sharedMvidOverrideForTest = null, bool exactEndgame = false)
    {
        Guid runtime = runtimeMvidOverrideForTest ?? typeof(ModelCapabilities).Module.ModuleVersionId;
        Guid? expectedShared = exactEndgame
            ? runtime == ExactEndgameHost.Runtime ? ExactEndgameHost.Shared : null
            : ReviewedSharedModule(runtime);
        if (expectedShared == null)
            return "ritsu-capability-version";
        if (AuditedMetadata.Value is not { } metadata || UsesDirectRegistry(runtime) != (metadata.Table == null))
            return "ritsu-capability-layout";
        Guid sharedMvid = sharedMvidOverrideForTest ?? (metadata.Table == null
            ? typeof(STS2RitsuLib.Const).Module.ModuleVersionId : metadata.Collections.FieldType.Module.ModuleVersionId);
        if (sharedMvid != expectedShared)
            return "ritsu-capability-version";
        return HasActiveCapabilitySources(metadata) ? "ritsu-capability-source" : null;
    }

    internal static void Validate()
    {
        if (AuditedMetadata.Value is not { } metadata)
            return;
        if (metadata.ModifierLock.GetValue(null) is Lock modifierLock)
        {
            using (modifierLock.EnterScope())
            {
                if (metadata.Modifiers.GetValue(null) is ICollection modifiers && modifiers.Count != 0)
                    throw new PredictionUnsupportedException(
                        "Unsupported RitsuLib default capability modifier; future model behavior is not mirrored.");
            }
        }
        if (metadata.Entries() is not { } table)
            return;
        // The audited ConditionalWeakTable enumerates existing values, including
        // prototypes that may only become reachable later. It creates no hosts.
        foreach (object entry in table)
        {
            if (metadata.Value(entry) is not { } collection)
                continue;
            if (metadata.Capabilities.GetValue(collection) is ICollection capabilities && capabilities.Count != 0)
                throw new PredictionUnsupportedException(
                    "Unsupported RitsuLib attached model capability; its callbacks are not mirrored.");
            if (metadata.UnknownEntries.GetValue(collection) is ICollection unknown && unknown.Count != 0)
                throw new PredictionUnsupportedException(
                    "Unsupported RitsuLib saved model capability; an empty active list does not certify its future behavior.");
        }
    }

    private static bool HasActiveCapabilitySources(Metadata metadata)
    {
        if (metadata.ModifierLock.GetValue(null) is not Lock modifierLock)
            return true;
        using (modifierLock.EnterScope())
        {
            if (metadata.Modifiers.GetValue(null) is not ICollection modifiers || modifiers.Count != 0)
                return true;
        }
        if (metadata.Entries() is not { } table)
            return true;
        foreach (object entry in table)
        {
            if (metadata.Value(entry) is not { } collection)
                return true;
            if (metadata.Capabilities.GetValue(collection) is not ICollection capabilities || capabilities.Count != 0)
                return true;
            if (metadata.UnknownEntries.GetValue(collection) is not ICollection unknown || unknown.Count != 0)
                return true;
        }
        return false;
    }

    private static Metadata? TryCaptureMetadata()
    {
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        FieldInfo? collections = typeof(ModelCapabilities).GetField("Collections", BindingFlags.NonPublic | BindingFlags.Static);
        Type? host = collections?.FieldType;
        bool direct = host == typeof(ConditionalWeakTable<AbstractModel, ModelCapabilitySet>);
        FieldInfo? table = direct ? null : host?.GetField("_table", fields);
        Type? tableType = direct ? host : table?.FieldType;
        if (collections == null || tableType is not { IsGenericType: true }) return null;
        Type[] tableArgs = tableType.GetGenericArguments();
        if (tableArgs.Length != 2)
            return null;
        Type box = tableArgs[1];
        Type entry = typeof(KeyValuePair<,>).MakeGenericType(tableArgs);
        PropertyInfo? entryValue = entry.GetProperty("Value");
        Type? defaults = typeof(ModelCapabilities).Assembly.GetType("STS2RitsuLib.Models.Capabilities.ModelCapabilityDefaults");
        FieldInfo? boxValue = direct ? null : box.GetField("<Value>k__BackingField", fields);
        FieldInfo? capabilities = typeof(ModelCapabilitySet).GetField("_capabilities", fields);
        FieldInfo? unknownEntries = typeof(ModelCapabilitySet).GetField("_unknownEntries", fields);
        FieldInfo? modifiers = defaults?.GetField("Modifiers", BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo? modifierLock = defaults?.GetField("SyncRoot", BindingFlags.NonPublic | BindingFlags.Static);
        return entryValue is null || (!direct && boxValue is null) || capabilities is null
            || unknownEntries is null || modifiers is null || modifierLock is null
                ? null
                : new(collections, table, entryValue, boxValue, capabilities, unknownEntries, modifiers, modifierLock);
    }
}
