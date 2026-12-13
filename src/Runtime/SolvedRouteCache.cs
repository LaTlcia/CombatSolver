using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;

namespace CombatSolver;

/// <summary>Persists value-only plans independently of a live combat's lifetime.</summary>
internal sealed partial class SolvedRouteCache(string path)
{
    private const int MaximumEntries = 64;
    public string Path { get; } = path;
    internal string VictoryScope { get; private init; } = path;
    private string? RootKey { get; init; }

    public static SolvedRouteCache Capture(
        CombatState state,
        CombatRootSnapshot root,
        SearchPolicySnapshot policy,
        BattleDamageSnapshot damage)
    {
        PacketWriter writer = new() { WarnOnGrow = false };
        NetFullCombatState native = NetFullCombatState.FromRun(state.RunState, justFinishedAction: null);
        // These network sequencing counters change on reload without changing combat.
        native.nextChoiceIds.Clear();
        native.nextRewardIds.Clear();
        native.Serialize(writer);
        foreach (var player in state.Players)
            NetFullCombatState.CombatPileState.From(player.Deck).Serialize(writer);
        writer.ZeroByteRemainder();
        byte[] rootIdentity = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema = 1,
            Solver = typeof(SolvedRouteCache).Module.ModuleVersionId,
            Game = typeof(CombatState).Module.ModuleVersionId,
            Mods = ModManager.Mods.Select(mod => new
            {
                Id = mod.manifest?.id,
                Version = mod.version?.ToString(),
                mod.state,
                Assemblies = mod.assemblies.Select(assembly => assembly.ManifestModule.ModuleVersionId).ToArray(),
            }).ToArray(),
            Seed = state.RunState.Rng.StringSeed,
            state.RunState.CurrentActIndex,
            state.RunState.TotalFloor,
            state.RunState.AscensionLevel,
            root.Rules,
            Encounter = state.Encounter?.Id.Entry,
            Modifiers = state.Modifiers.Select(modifier => modifier.Id.Entry).ToArray(),
            Native = writer.Buffer.AsSpan(0, writer.BytePosition).ToArray(),
            root.ContinuationStamp.StateText,
        });
        string directory = ProjectSettings.GlobalizePath("user://combat-solver-routes");
        // Start and Play have different native packet contents, including their phase.
        // The permanent deck is still part of both identities. Serialize it separately:
        // the packet writer can share bits across the boundary between two records.
        var deck = new PacketWriter { WarnOnGrow = false };
        foreach (var player in state.Players)
            NetFullCombatState.CombatPileState.From(player.Deck).Serialize(deck);
        deck.ZeroByteRemainder();
        var battle = JsonSerializer.SerializeToUtf8Bytes(new
        {
            state.RunState.Rng.StringSeed, state.RunState.CurrentActIndex, state.RunState.TotalFloor,
            state.RunState.AscensionLevel, root.Rules, Encounter = state.Encounter?.Id.Entry,
            Modifiers = state.Modifiers.Select(modifier => modifier.Id.Entry),
            Deck = Convert.ToHexString(SHA256.HashData(deck.Buffer.AsSpan(0, deck.BytePosition)))
        });
        return ForPolicy(directory, Convert.ToHexString(SHA256.HashData(rootIdentity)), policy, damage,
            Convert.ToHexString(SHA256.HashData(battle)));
    }

    public SolvedRouteCache WithPolicy(SearchPolicySnapshot policy, BattleDamageSnapshot damage)
        => ForPolicy(System.IO.Path.GetDirectoryName(Path)!,
            RootKey ?? throw new InvalidOperationException("Route cache has no captured native root."), policy, damage, BridgeIdentity);

    internal static string CaptureVictoryScope(string rootKey, SearchPolicySnapshot policy, BattleDamageSnapshot damage)
    {
        // Completed plans remain executable if only the search effort changes.
        byte[] scope = JsonSerializer.SerializeToUtf8Bytes(new
        {
            rootKey, damage,
            policy.PotionPolicy,
            policy.PotionStrategy.Directives,
            policy.GrowthBudgets,
            policy.RelicTargets,
            policy.Act3BossStrategy,
            policy.BrightestFlameMaxHpLossLimit,
            policy.GrowthOpportunityTargets,
            policy.IgnoreLongTermRewards,
            policy.IncludeTurnSetup,
            policy.TheftPolicy, policy.HopperRecoveryHpAllowance,
            policy.ActTransitionBossHpStrategy,
            policy.FinalBossHpStrategy,
            policy.AcceptableBattleHpLoss,
            policy.StopAtAcceptableBattleHpLoss,
            policy.PredictPotionReward,
        });
        return Convert.ToHexString(SHA256.HashData(scope));
    }

    internal static SolvedRouteCache ForPolicy(string directory, string rootKey,
        SearchPolicySnapshot policy, BattleDamageSnapshot damage, string? bridgeIdentity = null)
    {
        string victoryScope = CaptureVictoryScope(rootKey, policy, damage);
        byte[] identity = JsonSerializer.SerializeToUtf8Bytes(new
        {
            victoryScope, policy.Profile,
            Ils = policy.Ils is { } ils ? ils with { Seed = 0 } : null,
            policy.UseBeamWidthPortfolio,
            policy.UseNoveltyPortfolio,
            policy.EarlyTurnExplorationDepth,
            policy.EarlyTurnExplorationBudgetMilliseconds,
            policy.PredictPotionReward,
            policy.NoveltyBudget,
            policy.BeamWidthPortfolioWidths,
            policy.BeamWidthPortfolioPlainBaselineMember,
            policy.PileOrderInvariantMask,
            policy.StateKeySalt,
            policy.TranspositionPruningDisabledMask,
            policy.MemoryNoProgressRecoveryLimit,
            PortfolioSelector = policy.PortfolioExperiment?.Model?.ModelId,
            policy.FixedBudget,
            policy.BudgetOverrideMilliseconds,
        });
        string key = Convert.ToHexString(SHA256.HashData(identity));
        return new SolvedRouteCache(System.IO.Path.Combine(directory, key + ".json")) {
            RootKey = rootKey, VictoryScope = victoryScope, BridgeIdentity = bridgeIdentity,
            IsSetup = policy.IncludeTurnSetup,
            PlayScope = bridgeIdentity == null ? null :
                CaptureVictoryScope(bridgeIdentity, policy with { IncludeTurnSetup = false }, damage)
        };
    }

    // 缓存是可选功能：读不出来按未命中处理，坏文件改名留作诊断，搜索照常进行。
    public SolverResult? Read(IntentForecast currentForecast)
        => AncillaryWork.Try("READ_FAILED", () => ReadCore(currentForecast), Log);

    // A failed bounded search is a candidate, not a reusable proof of death.
    public SolverResult? ReadReusable(IntentForecast forecast)
        => Read(forecast) is { OnlyDeathRoutesFound: false } result ? result : null;

    private SolverResult? ReadCore(IntentForecast currentForecast)
    {
        if (!File.Exists(Path))
            return null;
        try
        {
            using FileStream stream = File.OpenRead(Path);
            SolverResult result = JsonSerializer.Deserialize<SolverResult>(stream, Options(currentForecast))
                ?? throw new InvalidDataException($"Empty solved route: {Path}");
            if (!result.TryValidateTurnOutcomes(out string? failure))
            {
                Log($"INCOMPLETE_TURN_OUTCOMES path={Path} reason={failure}");
                return null;
            }
            result.WasRestoredFromCache = true;
            if (EligiblePlay(result)) IndexPlay(result, SerializeRoute(result));
            return result;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or NotSupportedException)
        {
            // 只隔离内容损坏的文件；被占用、无权限等 IO 失败下次可能恢复，不动原文件。
            AncillaryWork.Run("QUARANTINE_FAILED", () => File.Move(Path, Path + QuarantineSuffix, overwrite: true), Log);
            throw;
        }
    }

    internal static byte[] SerializeRoute(SolverResult result)
    {
        result.AssertCompleteTurnOutcomes();
        return JsonSerializer.SerializeToUtf8Bytes(result, Options(result.Forecast));
    }

    internal static SolverResult DeserializeRoute(ReadOnlySpan<byte> bytes, IntentForecast currentForecast)
    {
        SolverResult result = JsonSerializer.Deserialize<SolverResult>(bytes, Options(currentForecast))
            ?? throw new InvalidDataException("录像包中的预计算路线为空。");
        if (!result.TryValidateTurnOutcomes(out string? failure))
            throw new InvalidDataException($"录像路线回合统计不完整：{failure}。");
        return result;
    }

    // Writes are optional; a cache failure must not hide the outcome of a fresh solve.
    public void StoreIfBetter(SolverResult result, CombatRootSnapshot root, SearchPolicySnapshot policy)
        => AncillaryWork.Run("STORE_FAILED", () =>
        {
            if (result.WasRestoredFromCache || result.ResultScope != SolverResultScope.SearchCompletion)
                return;
            // Independent game processes can share a profile. Keep compare-and-replace
            // atomic across them; readers see either complete file via the rename below.
            using var writer = new System.Threading.Mutex(false, "CombatSolver.Route." + System.IO.Path.GetFileNameWithoutExtension(Path));
            try { if (!writer.WaitOne(0)) return; }
            catch (AbandonedMutexException) { /* The previous process exited. We own the mutex. */ }
            try
            {
                SolverResult? existing = Read(root.Forecast);
                if (existing == null && File.Exists(Path)) return; // Locked or otherwise unreadable.
                if (existing != null)
                {
                    var candidate = CombatSearchCoordinator.CapturePortfolioQuality(root, policy, result);
                    var incumbent = CombatSearchCoordinator.CapturePortfolioQuality(root, policy, existing);
                    bool better = result.CompleteVictoryCost is { } win
                        ? existing.CompleteVictoryCost is not { } old || win.CompareTo(old) < 0
                        : existing.CompleteVictoryCost == null && SolverInterimResultOrdering.IsBetter(candidate, incumbent);
                    if (result.CompleteVictoryCost != null && existing.CompleteVictoryCost != null)
                    {
                        result = SolverResult.SelectVictory(result, existing);
                        if (ReferenceEquals(result, existing)) return;
                    }
                    else if (!better) return;
                }
                Write(result);
            }
            finally { writer.ReleaseMutex(); }
        }, Log);

    private void Write(SolverResult result)
    {
        string directory = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(directory);
        byte[] bytes = SerializeRoute(result);
        string temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, Path, overwrite: true);
            if (EligiblePlay(result)) IndexPlay(result, bytes);
        }
        finally
        {
            AncillaryWork.Run("TEMP_CLEANUP_FAILED", () => File.Delete(temporary), Log);
        }
        DirectoryInfo info = new(directory);
        foreach (FileInfo obsolete in info.GetFiles("*.json")
                     .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaximumEntries)
                     .Concat(info.GetFiles("*" + QuarantineSuffix)
                         .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaximumQuarantinedEntries)))
            AncillaryWork.Run("CLEANUP_FAILED", obsolete.Delete, Log);
    }

    private const string QuarantineSuffix = ".bad";
    private const int MaximumQuarantinedEntries = 8;

    private static void Log(string message)
        => Entry.Logger.Warn($"[CombatSolver/RouteCache] {message}");

    private static JsonSerializerOptions Options(IntentForecast forecast)
    {
        DefaultJsonTypeInfoResolver resolver = new();
        resolver.Modifiers.Add(info =>
        {
            if (info.Type != typeof(SolverResult))
                return;
            foreach (JsonPropertyInfo property in info.Properties)
            {
                PropertyInfo member = typeof(SolverResult).GetProperty(property.Name)!;
                if (member.GetSetMethod(nonPublic: true) is { } setter)
                    property.Set = (instance, value) => setter.Invoke(instance, [value]);
            }
        });
        JsonSerializerOptions options = new() { TypeInfoResolver = resolver };
        options.Converters.Add(new ForecastReferenceConverter(forecast));
        return options;
    }

    // Forecast contains live Creature/MoveState references. The exact root supplies a
    // newly captured forecast on reload; those objects never enter the cache file.
    private sealed class ForecastReferenceConverter(IntentForecast forecast) : JsonConverter<IntentForecast>
    {
        public override IntentForecast Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.True)
                throw new JsonException("Expected captured-root forecast reference.");
            return forecast;
        }

        public override void Write(Utf8JsonWriter writer, IntentForecast value, JsonSerializerOptions options)
            => writer.WriteBooleanValue(true);
    }
}
