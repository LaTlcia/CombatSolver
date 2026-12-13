using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;
using STS2RitsuLib.Models.Capabilities;

namespace CombatSolver;

internal static class ExactEndgameHost
{
    // Independent of the healing bound. Both builds use the same empty
    // capability and combat listener checks. 0.6.21 one-shot callbacks are
    // published in the same topic snapshots, and replay holds events only.
    internal static readonly Guid Game = new("28a8de2d-31d6-4d10-8f3c-1ca84787b1b3");
    private static readonly Guid Runtime0619 = new("4a93bb17-0e01-4cc5-8e2e-d3d206a9d4f0");
    internal static readonly Guid Shared = new("8398c166-15c1-4171-8000-5200ac98fe21"); // 0.6.19
    private static readonly Guid Runtime0621 = new("c07166b2-49ce-47b4-a557-66da00a8fe65");
    private static readonly Guid Shared0621 = new("7b832761-3cec-4ba2-b803-720c6f1fc0a0");

    private static readonly (Guid Runtime, Guid Shared)? ReviewedPair = MatchLoadedPair();
    internal static Guid Runtime => ReviewedPair?.Runtime ?? Guid.Empty;

    private static (Guid Runtime, Guid Shared)? MatchLoadedPair()
    {
        if (typeof(CombatState).Module.ModuleVersionId != Game) return null;
        var runtime = typeof(ModelCapabilities).Module.ModuleVersionId;
        var shared = typeof(STS2RitsuLib.Const).Module.ModuleVersionId;
        return runtime == Runtime0619 && shared == Shared || runtime == Runtime0621 && shared == Shared0621
            ? (runtime, shared) : null;
    }

    internal static Guid? ReviewedSharedModule(Guid runtime)
        => ReviewedPair is { } pair && runtime == pair.Runtime ? pair.Shared : null;

    internal static bool IsReviewed(CombatState state, IEnumerable<CardModel> cards)
    {
        if (ReviewedPair == null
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
        return module.Assembly == typeof(ExactEndgameHost).Assembly
            || module == typeof(ModelCapabilities).Module || module == typeof(STS2RitsuLib.Const).Module
            || module.Assembly == Assembly.GetEntryAssembly()
                && module.Assembly.GetName().Name is "OfflineSearchHarness" or "CombatSolver.SearchWorker";
    }
}
