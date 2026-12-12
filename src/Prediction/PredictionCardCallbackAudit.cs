using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;
using STS2RitsuLib.Combat.Healing;
using static CombatSolver.PredictionPlayerPotionCallbackAudit;

namespace CombatSolver;

// These notifications bypass model hooks and may restore HP. This rejects
// unreviewed audiences at the stable root; it is not a complete UI certificate.
internal static class PredictionCardCallbackAudit
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.DeclaredOnly;
    private static readonly string[] EventNames =
    [
        nameof(CardModel.AfflictionChanged), nameof(CardModel.EnchantmentChanged),
        nameof(CardModel.EnergyCostChanged), nameof(CardModel.KeywordsChanged),
        nameof(CardModel.ReplayCountChanged), nameof(CardModel.Played),
        nameof(CardModel.Drawn), nameof(CardModel.StarCostChanged),
        nameof(CardModel.Upgraded), nameof(CardModel.Forged),
    ];
    private static readonly FieldInfo?[] EventFields = EventNames
        .Select(name => typeof(CardModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        .ToArray();
    private static readonly MethodInfo? TrackerNotification = typeof(CombatStateTracker)
        .GetMethod("OnCardValueChanged", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
    private static readonly Type? HandCardHolderType = typeof(CardModel).Assembly
        .GetType("MegaCrit.Sts2.Core.Nodes.Cards.Holders.NHandCardHolder");
    private static readonly MethodInfo? HandCardFlash = HandCardHolderType?.GetMethod(
        "Flash", Fields, null, Type.EmptyTypes, null);
    private static readonly Type? CardDisplayType = typeof(CardModel).Assembly
        .GetType("MegaCrit.Sts2.Core.Nodes.Cards.NCard");
    private static readonly MethodInfo? AfflictionDisplay = CardDisplayType?.GetMethod(
        "OnAfflictionChanged", Fields, null, Type.EmptyTypes, null);
    private static readonly MethodInfo? ReloadOverlay = CardDisplayType?.GetMethod(
        "ReloadOverlay", Fields, null, Type.EmptyTypes, null);
    private const string ContentPatches = "STS2RitsuLib.Scaffolding.Content.Patches.";
    private const BindingFlags RegistryFields = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
    private static readonly Type? MaterialRegistry = typeof(HealHook).Assembly.GetType(ContentPatches + "ExternalCardMaterialOverrideRegistry");
    private static readonly FieldInfo?[] ProviderTables = new[] { "FrameProviders", "PortraitProviders", "BannerProviders", "PoolFrameProviders" }
        .Select(name => MaterialRegistry?.GetField(name, RegistryFields)).ToArray();
    private static readonly MethodInfo?[] EnchantmentDisplay =
    [
        CardDisplayType?.GetMethod("OnEnchantmentChanged", Fields, null, Type.EmptyTypes, null),
        CardDisplayType?.GetMethod("UnsubscribeFromEnchantment", Fields, null, [typeof(EnchantmentModel)], null),
        CardDisplayType?.GetMethod("SubscribeToEnchantment", Fields, null, [typeof(EnchantmentModel)], null),
        CardDisplayType?.GetMethod("UpdateEnchantmentVisuals", Fields, null, Type.EmptyTypes, null),
    ];
    private static readonly Type? RitsuDebugPanelType = typeof(HealHook).Assembly
        .GetType("STS2RitsuLib.Settings.RitsuDebugToolsPanel");
    private static readonly MethodInfo? RitsuPanelRefresh = RitsuDebugPanelType?.GetMethod(
        "ScheduleStateRefresh", Fields, null, Type.EmptyTypes, null);

    private static bool IsSafeOverlay()
    {
        if (ReloadOverlay is null)
            return false;
        if (Harmony.GetPatchInfo(ReloadOverlay) is not { } patches || patches.Prefixes.Count == 0 && !HasNonPrefixPatches(patches))
            return true;
        // The overlay patch consumes the already audited model capabilities.
        // Visual refresh can also invoke material providers for vanilla cards.
        const string hover = ContentPatches + "HoverTipCardVisualContextPatch";
        const string visual = ContentPatches + "CardVisualRefreshPatch";
        const string overlay = "STS2RitsuLib.Models.Capabilities.Patches.CardOverlayCapabilityPatches+ReloadOverlayPatch";
        if (patches.Transpilers.Count + patches.InnerPrefixes.Count + patches.InnerPostfixes.Count != 0
            || !patches.Prefixes.All(p => IsReviewedRitsuPatch(p, hover, "Prefix") || IsReviewedRitsuPatch(p, visual, "Prefix"))
            || !patches.Finalizers.All(p => IsReviewedRitsuPatch(p, hover, "Finalizer") || IsReviewedRitsuPatch(p, visual, "Finalizer"))
            || !patches.Postfixes.All(p => IsReviewedRitsuPatch(p, overlay, "Postfix") || IsReviewedRitsuPatch(p, visual, "Postfix"))
            || MaterialRegistry?.GetField("SyncRoot", RegistryFields)?.GetValue(null) is not Lock gate)
            return false;
        using (gate.EnterScope())
            return ProviderTables.All(field => field?.GetValue(null) is System.Collections.ICollection { Count: 0 });
    }

    internal static string? Capture(IEnumerable<CardModel> cards, bool exactEndgame = false)
    {
        if ((!IsAuditedGameMvid(typeof(CardModel).Module.ModuleVersionId)
            && !(exactEndgame && ExactEndgameHost.Game == typeof(CardModel).Module.ModuleVersionId))
            || EventFields.Any(field => field?.FieldType != typeof(Action))
            || TrackerNotification is null)
            return "card-event-layout";
        if (IsPatched(TrackerNotification))
            return "card-tracker-patch:OnCardValueChanged";

        CombatStateTracker tracker = CombatManager.Instance.StateTracker;
        HashSet<CardModel> seen = new(ReferenceEqualityComparer.Instance);
        bool? safeOverlay = null;
        foreach (CardModel card in cards)
        {
            if (!seen.Add(card))
                continue;
            foreach (FieldInfo? field in EventFields)
            {
                if (field!.GetValue(card) is not Delegate audience)
                    continue;
                foreach (Delegate callback in audience.GetInvocationList())
                {
                    if (ReferenceEquals(callback.Target, tracker)
                        && callback.Target?.GetType() == typeof(CombatStateTracker)
                        && callback.Method == TrackerNotification)
                        continue;
                    if (CardDisplayType is not null && callback.Target?.GetType() == CardDisplayType)
                    {
                        if (field.Name == nameof(CardModel.AfflictionChanged) && callback.Method == AfflictionDisplay
                            && !IsPatched(callback.Method) && (safeOverlay ??= IsSafeOverlay()))
                            continue;
                        if (field.Name == nameof(CardModel.EnchantmentChanged) && callback.Method == EnchantmentDisplay[0]
                            && EnchantmentDisplay.All(method => method is not null && !IsPatched(method)))
                            continue;
                    }
                    if (HandCardHolderType is not null && HandCardFlash is not null
                        && (IsAuditedGameMvid(HandCardHolderType.Module.ModuleVersionId)
                            || exactEndgame && HandCardHolderType.Module.ModuleVersionId == ExactEndgameHost.Game)
                        && callback.Target?.GetType() == HandCardHolderType
                        && callback.Method == HandCardFlash
                        && !IsPatched(HandCardFlash))
                        continue;
                    if (RitsuDebugPanelType is not null && RitsuPanelRefresh is not null
                        && (PredictionRitsuHealingAudit.IsAuditedRuntimeMvid(RitsuDebugPanelType.Module.ModuleVersionId)
                            || exactEndgame && RitsuDebugPanelType.Module.ModuleVersionId == ExactEndgameHost.Runtime)
                        && callback.Target?.GetType() == RitsuDebugPanelType
                        && callback.Method == RitsuPanelRefresh
                        && !IsPatched(RitsuPanelRefresh)
                        && PredictionHealthCallbackAudit.CaptureRitsuDebugPanel(callback.Target!, exactEndgame) is null)
                        continue;
                    return "card-callback:" + field.Name + ":" + card.Id.Entry + ":"
                        + callback.Method.DeclaringType?.FullName + ":" + callback.Method.Name;
                }
            }
        }
        return null;
    }
}
