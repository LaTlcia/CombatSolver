using System.Security.Cryptography;
using System.Text.Json;
using MegaCrit.Sts2.Core.AutoSlay.Helpers;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace CombatSolver;

internal static class MapDecisionCapture
{
    // UI and CPU scheduling changes leave completed branches and pending workers valid.
    internal static byte[] PolicyBytes(SolverSettingsData data, SolverSearchProfile profile) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            profile, data.PotionPolicy, data.PotionDirectives, data.PredictPotionReward,
            data.RelicStrategyEnabled, data.RelicCounterRules, data.GrowthBudgets,
            data.BrightestFlameMaxHpLossLimit, data.IgnoreLongTermRewards, data.HopperRecoveryHpAllowance,
            data.ActTransitionBossHpStrategy, data.FinalBossHpStrategy,
            data.AcceptableBattleHpLoss, data.StopAtAcceptableBattleHpLoss,
            data.UseBeamWidthPortfolio, data.UseNoveltyPortfolio, data.UseEarlyTurnExploration,
        });

    // Loading a save publishes State before the awaited reload counter completes and NetService is set.
    private static RunManager? PreviewManager(RunState run)
    {
        var manager = RunManager.Instance;
        return manager?.NetService != null && run.Players.Count == 1 && manager.IsSingleplayerOrFakeMultiplayer
            ? manager : null;
    }

    internal static bool CanPreviewRest(RunState run) =>
        PreviewManager(run) is { } manager && CanChooseHeal(run, manager);

    private static bool CanChooseHeal(RunState run, RunManager manager)
    {
        if (run.CurrentRoom is not RestSiteRoom camp || NRestSiteRoom.Instance is not { } view)
            return false;
        return camp.Options.OfType<HealRestSiteOption>().Any(option =>
            option.IsEnabled && view.GetButtonForOption(option) is { IsEnabled: true }) &&
            manager.RestSiteSynchronizer.GetChosenOptionIndex(run.Players[0].NetId) == null;
    }

    internal static (MapPreviewRequest Request, PreviewMapStep[][] Exits)? Capture(RunState run, NMapScreen? screen)
    {
        if (PreviewManager(run) is not { } manager || CombatManager.Instance.IsInProgress) return null;
        bool rest = CanChooseHeal(run, manager);
        if (!rest && screen is not { IsOpen: true, IsTravelEnabled: true, IsTraveling: false }) return null;
        PreviewMapStep[] exits = rest ? [] : UiHelper.FindAll<NMapPoint>(screen!)
            .Where(p => p.State == MapPointState.Travelable && p.IsEnabled)
            .Select(p => new PreviewMapStep(p.Point.coord.col, p.Point.coord.row))
            .Distinct().OrderBy(p => p.Row).ThenBy(p => p.Col).ToArray();
        if (!rest && exits.Length == 0) return null;
        // Serialize an owned run with the actual settled room attached; a pre-entry save would reroll the room.
        var save = manager.ToSave(run.CurrentRoom);
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(save, JsonSerializationUtility.GetTypeInfo<SerializableRun>());
        save.SaveTime = save.RunTime = 0;
        save.MapDrawings = null;
        byte[] state = JsonSerializer.SerializeToUtf8Bytes(save, JsonSerializationUtility.GetTypeInfo<SerializableRun>());
        var settings = SolverSettings.CaptureSerializedSettings();
        var data = SolverSettings.Current;
        var profile = SolverSettings.Capture().Profile;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(state);
        hash.AppendData(PolicyBytes(data, profile));
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(exits));
        if (rest) hash.AppendData("HEAL"u8);
        string token = Convert.ToHexString(hash.GetHashAndReset());
        var request = new MapPreviewRequest(Guid.NewGuid(), typeof(CombatState).Module.ModuleVersionId,
            typeof(MapPreviewRequest).Module.ModuleVersionId, token, raw, [], settings,
            CombatSearchCoordinator.AdaptiveIls.Seed, profile.MaxExpandedNodes, profile.SoftTimeBudgetMilliseconds)
            { PotionPolicy = data.PotionPolicy, RestAtRoot = rest };
        return (request, rest ? [Array.Empty<PreviewMapStep>()] : exits.Select(exit => new[] { exit }).ToArray());
    }
}
