using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;

namespace CombatSolver;

internal static class ExactEndgameHost
{
    // The 0.115.0 game and 0.6.19 capability/health registries examined for
    // the closed, potion-free combat domain. Other proof/pruning policies keep
    // their own version admission and their original callback checks.
    internal static readonly Guid Game = new("28a8de2d-31d6-4d10-8f3c-1ca84787b1b3");
    internal static readonly Guid Runtime = new("4a93bb17-0e01-4cc5-8e2e-d3d206a9d4f0");
    internal static readonly Guid Shared = new("8398c166-15c1-4171-8000-5200ac98fe21");

    internal static bool IsReviewed(CombatState state, IEnumerable<CardModel> cards)
    {
        if (typeof(CombatState).Module.ModuleVersionId != Game
            || ModManager.GetLoadedMods().Any(m => m.manifest?.id is not ("CombatSolver" or "STS2-RitsuLib"))) return false;
        if (PredictionRitsuCapabilityAudit.CaptureHealingRejection(exactEndgame: true) != null
            || PredictionRitsuHealingAudit.CaptureHealingRejection(exactEndgame: true) != null
            || PredictionHealthCallbackAudit.Capture(state, exactEndgame: true) != null
            || PredictionCardCallbackAudit.Capture(cards, exactEndgame: true) != null) return false;
        foreach (var target in Harmony.GetAllPatchedMethods())
        {
            if (Harmony.GetPatchInfo(target) is not { } info) continue;
            if (info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
                .Concat(info.InnerPrefixes).Concat(info.InnerPostfixes).Any(p => !KnownPatch(p))) return false;
        }
        return true;
    }

    private static bool KnownPatch(Patch patch)
    {
        Module module = patch.PatchMethod.Module;
        return module.Assembly == typeof(ExactEndgameHost).Assembly || module.ModuleVersionId == Runtime
            || module.ModuleVersionId == Shared
            || module.Assembly == Assembly.GetEntryAssembly()
                && module.Assembly.GetName().Name is "OfflineSearchHarness" or "CombatSolver.SearchWorker";
    }
}
