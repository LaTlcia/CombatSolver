using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

/// <summary>
/// 离线搜索宿主（<c>tools/search/OfflineSearchHarness</c>）的入口。宿主是一个不启动 Godot 的普通
/// .NET 进程，需要做两件在游戏内由无人测试协议主机和 <c>ScenarioBuilder</c> 做的事：
/// 按无人测试的口径设一次搜索预算开关，以及按生成场景的顺序注入跑局装备。
/// 这里把这两件事转出去，方法体仍然是原来那些——宿主不复刻、也不再用反射去写私有成员。
/// 本文件只新增成员：不给它们传值时，游戏内的每一条路径与改动前完全一致。
/// </summary>
internal sealed partial class UnattendedTestRunner
{
    /// <summary>
    /// 离线会话要覆盖的搜索口径。字段与 <see cref="UnattendedTestRequest"/> 上的同名项一一对应，
    /// 真正的解析与校验仍由 <c>ProtocolHost.ConfigureSearchOverrides</c> 做。
    /// </summary>
    internal sealed record OfflineSessionOptions
    {
        /// <summary>固定搜索预算（无人测试的默认口径）。</summary>
        public bool FixedSearchBudget { get; init; } = true;

        public bool VerifyIncrementalSearch { get; init; }

        public bool MeasureSearchPhases { get; init; }

        /// <summary>软时间预算毫秒；不给就沿用 profile 自己的。</summary>
        public int? SearchBudgetOverrideMilliseconds { get; init; }

        /// <summary>搜索并行度；不给就沿用设置里的值。</summary>
        public int? SearchMaxDegreeOfParallelism { get; init; }

        /// <summary>开宽度组合（生产协调器的组合成员通道）。</summary>
        public bool UseBeamWidthPortfolio { get; init; }

        /// <summary>组合成员宽度；不给就用协调器自己的默认成员集。</summary>
        public int[]? BeamWidthPortfolioWidths { get; init; }

        /// <summary>是否保留普通基线成员；不给就是保留（生产缺省）。只用于消融实验。</summary>
        public bool? BeamWidthPortfolioPlainBaselineMember { get; init; }

        /// <summary>实验用：状态键里顺序无关的牌堆位掩码（手牌=1/抽牌堆=2/弃牌堆=4/消耗堆=8）；缺省 0。</summary>
        public int PileOrderInvariantMask { get; init; }

        /// <summary>实验用：状态指纹异或盐（双射，只改数值不改相等关系）；缺省 0。</summary>
        public int StateKeySalt { get; init; }

        /// <summary>实验用：关掉转置支配剪枝的位（1=候选准入，2=展开准入）；缺省 0。</summary>
        public int TranspositionPruningDisabledMask { get; init; }

        /// <summary>实验用：转置支配表的合并条目上限（0 = 不设上限）；缺省 null = 生产默认上限。</summary>
        public int? TranspositionEntryLimit { get; init; }

        /// <summary>实验用：连续多少次无进展回收后提前收手；缺省 0，即关闭。</summary>
        public int MemoryNoProgressRecoveryLimit { get; init; }

        /// <summary>
        /// 离线宿主直连早期回合探索（0/1/2，缺省 0 即关闭）。只供 Coordinator 搜索测量。
        /// </summary>
        public int EarlyTurnExplorationDepth { get; init; }

        /// <summary>从请求开始计的早期探索总时限毫秒；不是续搜阶段额外增加的时长。</summary>
        public int EarlyTurnExplorationBudgetMilliseconds { get; init; } = 2_390_000;
    }

    /// <summary>
    /// 开一段离线会话：把 <paramref name="options"/> 按无人测试请求的同一套映射写进协议主机，
    /// 让 <c>SolverController.CaptureSearchPolicy</c> 读到与游戏内无人测试一致的口径。
    /// 释放返回值即还原（等价于一次无人测试请求结束）。
    /// </summary>
    internal static IDisposable BeginOfflineSession(OfflineSessionOptions options)
        => Host.BeginOfflineSession(options);

    private sealed partial class ProtocolHost
    {
        public IDisposable BeginOfflineSession(OfflineSessionOptions options)
        {
            ConfigureSearchOverrides(new UnattendedTestRequest
            {
                FixedSearchBudget = options.FixedSearchBudget,
                VerifyIncrementalSearch = options.VerifyIncrementalSearch,
                MeasureSearchPhases = options.MeasureSearchPhases,
                SearchBudgetOverrideMilliseconds = options.SearchBudgetOverrideMilliseconds,
                SearchMaxDegreeOfParallelismForTest = options.SearchMaxDegreeOfParallelism,
                UseBeamWidthPortfolioForTest = options.UseBeamWidthPortfolio ? true : null,
                BeamWidthPortfolioWidthsForTest = options.BeamWidthPortfolioWidths,
                BeamWidthPortfolioPlainBaselineMemberForTest =
                    options.BeamWidthPortfolioPlainBaselineMember,
                PileOrderInvariantMaskForTest = options.PileOrderInvariantMask == 0
                    ? null
                    : options.PileOrderInvariantMask,
                StateKeySaltForTest = options.StateKeySalt == 0 ? null : options.StateKeySalt,
                TranspositionPruningDisabledMaskForTest =
                    options.TranspositionPruningDisabledMask == 0
                        ? null
                        : options.TranspositionPruningDisabledMask,
                MemoryNoProgressRecoveryLimitForTest = options.MemoryNoProgressRecoveryLimit == 0
                    ? null
                    : options.MemoryNoProgressRecoveryLimit,
                TranspositionEntryLimitForTest = options.TranspositionEntryLimit,
                EarlyTurnExplorationDepthForTest = options.EarlyTurnExplorationDepth == 0
                    ? null
                    : options.EarlyTurnExplorationDepth,
            }, allowDirectOfflineEarlyTurnExploration: true,
                earlyTurnExplorationBudgetMilliseconds: options.EarlyTurnExplorationDepth == 0
                    ? null
                    : options.EarlyTurnExplorationBudgetMilliseconds);
            IsActive = true;
            AutomaticTurnSearchEnabled = false;
            return new OfflineSessionScope(this);
        }

        private sealed class OfflineSessionScope(ProtocolHost host) : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                host.Reset();
            }
        }
    }

    /// <summary>
    /// 离线宿主的生成场景会话：建一个不挂在 <c>NGame</c> 上的 runner，只用它的请求、产物写入器
    /// 和 <c>ScenarioBuilder</c>。注入顺序由宿主按 <c>ScenarioBuilder.BuildAsync</c> 复述，
    /// 每一步调的都是下面这些原方法。
    /// </summary>
    internal sealed class OfflineScenarioSession
    {
        private readonly UnattendedTestRunner _runner;

        private OfflineScenarioSession(UnattendedTestRunner runner) => _runner = runner;

        /// <summary>
        /// <paramref name="resolved"/> 为 null 时只建请求与写入器（宿主的「不走生成场景」那条路径）。
        /// </summary>
        internal static OfflineScenarioSession Create(
            UnattendedTestRequest request, ResolvedGeneratedCombatScenario? resolved = null)
        {
            // 离线没有 Godot 节点树。_host 只被「跑完退出游戏」「切 UI」这些路径用到，
            // 宿主一条都不走；构造函数本身不碰它。
            UnattendedTestRunner runner = new(host: null!, request, Host);
            runner._scenarioBuilder.OfflineGeneratedScenario = resolved;
            return new OfflineScenarioSession(runner);
        }

        internal UnattendedTestRequest Request => _runner._request;

        internal IReadOnlyList<string> CompletedChecks => _runner._completedChecks;

        internal async Task<CombatState> BuildTeamAsync(bool recordReplay)
        {
            var character = ResolveUnique(MegaCrit.Sts2.Core.Models.ModelDb.AllCharacters, Request.CharacterId, "角色");
            var encounter = ResolveUnique(MegaCrit.Sts2.Core.Models.ModelDb.AllEncounters, Request.EncounterId, "遭遇");
            return (await _runner._scenarioBuilder.BuildTeamAdviceAsync(character, encounter, recordReplay)).CombatState;
        }

        internal static Type GoldSubscriberType => typeof(UnknownGoldSubscriber);

        internal async Task AssertContractAsync(CombatState combat)
        {
            switch (Request.ScenarioId)
            {
                case "SOLO-TURN-CACHE": await _runner.AssertIlsTurnCacheAsync(combat, combat.Players.Single()); break;
                case "ILS-OPENING-MACROS": await _runner.AssertOpeningMacrosAsync(combat, combat.Players.Single()); break;
                case "SOLO-POLICY-WIDENING": await _runner.AssertPolicyExpansionAsync(combat); break;
                case "CHOICE-COMBINATION-CONTRACT":
                    _runner._completedChecks.Add(AssertChoiceCombinationContract(combat, combat.Players.Single()));
                    break;
                case "SOLO-ILS-JOINT":
                    await _runner.AssertTurnPowerContractAsync(combat);
                    await _runner.AssertIlsJointContractAsync(combat);
                    break;
                case "SOLO-RUNTIME-DIAGNOSTICS": await _runner.AssertRuntimeDiagnosticsAsync(combat); break;
                case "SOLO-LANE-QUOTAS":
                    await AssertLaneQuotasAsync();
                    _runner._completedChecks.Add("LaneQuota:PrimaryFloor:RecentWins:NewOpenings:Retirement:Takeover:Generation");
                    break;
                case "MODEL-CLONE-CONCURRENCY":
                    AssertModelCloneConcurrency(combat);
                    AssertPowerCloneConcurrency(combat);
                    _runner._completedChecks.Add("ModelCloneConcurrency:PowerCloneConcurrency");
                    break;
                case "MIRRORED-HOOK-FILTER": _runner.AssertMirroredHookFilter(combat, combat.Players.Single()); break;
                case "ORBIT-CAPTURED-ROOT": await _runner.AssertOrbitRootAsync(combat, combat.Players.Single()); break;
                case "SMART-POTION-CONSERVATION": await _runner.AssertPotionConservationAsync(combat, combat.Players.Single()); break;
                case "NATIVE-HEALING-CAPABILITY-BOUNDARY":
                    RegisterNativeHealingCapability();
                    await _runner.AssertNativeHealingCapabilityBoundaryAsync(combat, combat.Players.Single());
                    break;
                case "NATIVE-HEALING-CALLBACK-BOUNDARY":
                    await _runner.AssertNativeHealingCallbackBoundaryAsync(combat, combat.Players.Single());
                    break;
                case "COMPONENT-HEALING-BOUND": await _runner.AssertComponentHealingAsync(combat, combat.Players.Single(), offline: true); break;
                case "REMAINING-HEALING-BOUND": await _runner.AssertOfflineRemainingHealingAsync(combat, combat.Players.Single()); break;
                case "HEAL-BOUND-SAFE-ROOT":
                case "HEAL-BOUND-UNKNOWN-ROOT":
                    bool safe = Request.ScenarioId == "HEAL-BOUND-SAFE-ROOT";
                    if (!safe) InjectPotionForTest(combat.Players.Single(), "BLOOD_POTION");
                    await AssertCombatRootSnapshotAsync(combat, combat.Players.Single(), expectOnlyPostCombatHealing: safe);
                    _runner._completedChecks.Add("CombatRootSnapshot:PostCombatOnly=" + safe);
                    break;
                case "LONG-TERM-RESOURCE-STAGING":
                    AssertLongTermResourceStaging(combat, combat.Players.Single());
                    _runner._completedChecks.Add("LongTermResourceStaging:Uniform:Mixed:AncestorRanks:LiveIsolation");
                    break;
                case "LONG-TERM-RESOURCE-BEAM-CAP":
                    AssertLongTermResourceBeamCap(combat, combat.Players.Single());
                    _runner._completedChecks.Add("LongTermResourceBeamCap");
                    break;
                case "REMAINING-HEALING-DEFECT-PLAYER-PRISM":
                    var defect = combat.Players.Single();
                    await ClearPlayerPilesAsync(defect);
                    await InjectRelicAsync(defect, new() { RelicId = "BOOK_OF_FIVE_RINGS", AddWithoutObtainedEffects = true });
                    foreach (var id in new[] { "TURBO", "SPORE_MIND", "COMPACT" })
                        await InjectCardAsync(combat, defect, new() { CardId = id, Pile = "Hand" });
                    InjectPotionForTest(defect, "FOUL_POTION");
                    await _runner.RunDefectPrismHealingProbeAsync(combat, defect);
                    break;
                case "REMAINING-HEALING-LOUSE": await _runner.AssertRemainingHealingLouseAsync(combat, combat.Players.Single()); break;
                case "REMAINING-HEALING-POISON": await _runner.AssertRemainingHealingPoisonAsync(combat, combat.Players.Single()); break;
                case "REMAINING-HEALING-SILENT":
                    var silent = combat.Players.Single();
                    await ClearPlayerPilesAsync(silent);
                    await InjectCardAsync(combat, silent, new() { CardId = "THRUMMING_HATCHET", Pile = "Hand" });
                    InjectPotionForTest(silent, "STABLE_SERUM");
                    InjectPotionForTest(silent, "BLESSING_OF_THE_FORGE");
                    await _runner.AssertRemainingHealingSilentAsync(combat, silent);
                    break;
                case "IRON-GENERATION-HEALING": await _runner.AssertIronRemainingHealingAsync(combat, combat.Players.Single()); break;
                case "REGENT-POTION-CAP-BOUND": await _runner.AssertRegentPotionCapBoundAsync(combat, combat.Players.Single()); break;
                case "REGENT-REMAINING-HEALING": await _runner.AssertRegentRemainingHealingAsync(combat, combat.Players.Single()); break;
#if OFFLINE_SEARCH_EXPERIMENTS
                case "NATIVE-HEALING-ALL-ENCOUNTERS":
                    await _runner.AssertRefinementIncumbentAsync(combat, combat.Players.Single());
                    await _runner.AssertKnownHealingPolicyAsync(combat, combat.Players.Single());
                    break;
                case "REMAINING-HEALING-TAINTED":
                    var tainted = combat.Players.Single();
                    foreach (var extra in combat.Enemies.Skip(1).ToArray())
                        await MegaCrit.Sts2.Core.Commands.CreatureCmd.Escape(extra);
                    await ClearPlayerPilesAsync(tainted);
                    await InjectCardAsync(combat, tainted, new() { CardId = "DEFEND_SILENT", Pile = "Hand", AfflictionId = "TAINTED" });
                    await _runner.AssertRemainingHealingTaintedAsync(combat, tainted);
                    break;
                case "COMPONENT-SMART-BOUND": await _runner.AssertComponentSmartBoundAsync(combat, combat.Players.Single()); break;
                case "POTION-COST-INCUMBENT": await _runner.AssertPotionCostIncumbentAsync(combat, combat.Players.Single()); break;
                case "ZERO-ALLOWANCE-RELIC-INCUMBENT": await _runner.AssertZeroAllowanceRelicIncumbentAsync(combat, combat.Players.Single()); break;
                case "PRIMARY-INCUMBENT-REUSE": await _runner.AssertPrimaryIncumbentReuseAsync(combat, combat.Players.Single()); break;
                case "KNOWN-HEALING-MEMBERS": await _runner.AssertRefinementIncumbentAsync(combat, combat.Players.Single()); break;
                case "KNOWN-HEALING-OPENING": await _runner.AssertOpeningPlanIncumbentAsync(combat, combat.Players.Single()); break;
#endif
                case "KNOWN-HEALING-POLICY": await _runner.AssertKnownHealingPolicyAsync(combat, combat.Players.Single()); break;
                case "CARD-NOTIFICATION-BOUND": await _runner.AssertCardNotificationBoundAsync(combat, combat.Players.Single()); break;
                case "HP-LOSS-CLAMP": _runner.AssertHpLossClamping(combat, combat.Players.Single()); break;
                case "ZERO-CREDIT-GROWTH-PROOF":
                case "ZERO-CREDIT-GROWTH-PROOF-REGEN":
                    await _runner.AssertZeroCreditGrowthProofAsync(combat, combat.Players.Single(),
                        Request.ScenarioId.EndsWith("-REGEN", StringComparison.Ordinal));
                    break;
                case "GOLD-HEALING-CALLBACK":
                    await InjectRelicAsync(combat.Players.Single(), new() { RelicId = "DRAGON_FRUIT" });
                    await _runner.AssertGoldHealingCallbackAsync(combat, combat.Players.Single());
                    break;
                case "GOLD-HEALING-MECHANISMS": await _runner.AssertGoldHealingMechanismsAsync(combat, combat.Players.Single()); break;
                case "MAX-HP-HEALING-CALLBACKS": await _runner.AssertMaxHpHealingCallbacksAsync(combat, combat.Players.Single()); break;
                case "RELIC-MAX-HP-HEALING-BOUNDS": await _runner.AssertRelicMaxHpHealingBoundsAsync(combat, combat.Players.Single()); break;
                case "BATH-TOWEL-HEALING": await _runner.AssertBathTowelHealingAsync(combat, combat.Players.Single()); break;
                case "FEED-MAX-HP-CAP": await _runner.AssertFeedMaxHpCapAsync(combat, combat.Players.Single()); break;
                case "HP-MODIFIER-COLLECTIONS":
                    var player = combat.Players.Single();
                    await InjectRelicAsync(player, new() { RelicId = "LIZARD_TAIL" });
                    var before = ContinuationStamp.CaptureLive(combat);
                    _runner._completedChecks.Add(AssertHpModifierCollections(combat, player));
                    _runner._completedChecks.Add(AssertProjectedTailLookup(combat, player));
                    _runner._completedChecks.Add(AssertProjectedSandpitBoundary(combat, player));
                    if (ContinuationStamp.CaptureLive(combat) != before)
                        throw new InvalidOperationException("HP modifier contract changed live combat.");
                    break;
                case "SHOW-OFF-GROWTH":
                    await _runner.AssertAimRetentionAsync(combat, combat.Players.Single());
                    await _runner.AssertSoloArrowChoiceAsync(combat, combat.Players.Single());
                    await _runner.AssertFoolArrowMirrorsAsync(combat, combat.Players.Single());
                    await _runner.AssertShowOffGrowthAsync(combat, combat.Players.Single());
                    break;
                case "TURN-POWER-ORDERING": await _runner.AssertTurnPowerOrderingAsync(combat, combat.Players.Single()); break;
                case "AUTOMATION-CAPTURED-ROOT": await _runner.AssertAutomationRootAsync(combat, combat.Players.Single()); break;
                case "MELANCHOLY-OSTY-DEATH": await _runner.AssertMelancholyOstyDeathAsync(combat, combat.Players.Single()); break;
                case "CONSTRUCT-OSTY-RISK": await _runner.AssertConstructOstyRiskAsync(combat, combat.Players.Single()); break;
                case "SOLO-FORMS-RECAPTURE": await _runner.AssertSoloFormsAsync(combat); break;
                case "SOLO-SANDPIT-COST": await _runner.AssertSoloSandpitAsync(combat); break;
                case "SOLO-STEAM-RECAPTURE": await _runner.AssertSoloSteamAsync(combat); break;
                case "TEAM-POTION-JOINT-EXACT-4":
                    using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                        await _runner.AssertTeamClosedLossAsync(combat, SolverSearchProfile.Default, stop.Token);
                    break;
                default:
                    if (!Request.ScenarioId.StartsWith("TEAM-POTION-JOINT-", StringComparison.Ordinal))
                        throw new InvalidOperationException($"Unknown offline contract: {Request.ScenarioId}");
                    await _runner.AssertTeamPotionSearchAsync(combat);
                    break;
            }
        }

        internal string[][] SetupChoices
            => _runner._scenarioBuilder.OfflineGeneratedScenario?.Options.SetupChoices ?? [];

        internal void AddCompletedCheck(string check) => _runner._completedChecks.Add(check);

        internal void WriteGeneratedArtifact(string name, object value)
            => _runner._writer.WriteGeneratedArtifact(name, value);

        internal IDisposable? BeginSetupChoices() => _runner._scenarioBuilder.OfflineBeginSetupChoices();

        internal void PrepareStartingRelics(Player player)
            => _runner._scenarioBuilder.OfflinePrepareStartingRelics(player);

        internal Task PrepareAscendersBaneAsync(RunState runState, Player player)
            => _runner._scenarioBuilder.OfflinePrepareAscendersBaneAsync(runState, player);

        internal void PreparePotionSlots(Player player)
            => _runner._scenarioBuilder.OfflinePreparePotionSlots(player);

        internal void CaptureLoadout(RunState runState, Player player)
            => _runner._scenarioBuilder.OfflineCaptureLoadout(runState, player);

        internal void CaptureOpening(CombatState combat, Player player)
            => _runner._scenarioBuilder.OfflineCaptureOpening(combat, player);

        internal Task InjectInitialStateAsync(CombatState combat, Player player)
            => _runner._scenarioBuilder.InjectInitialStateAsync(combat, player);

        // 装备注入是 UnattendedTestRunner 自己的静态方法，宿主按 BuildAsync 的顺序调。
        internal static Task InjectRelicAsync(Player player, UnattendedRelicInjection injection)
            => UnattendedTestRunner.InjectRelicAsync(player, injection);

        internal static void ClearRunDeck(RunState runState, Player player)
            => UnattendedTestRunner.ClearRunDeck(runState, player);

        internal static Task InjectRunCardAsync(
            RunState runState, Player player, UnattendedCardInjection injection)
            => UnattendedTestRunner.InjectRunCardAsync(runState, player, injection);

        internal static void InjectPotionForTest(Player player, string potionId)
            => UnattendedTestRunner.InjectPotionForTest(player, potionId);

        /// <summary>用游戏自己的写入器把 <see cref="SolverResult"/> 折成 result.json 里的那份指标。</summary>
        internal UnattendedSolverMetrics? CaptureSolverMetrics(SolverResult result)
        {
            _runner._writer.CaptureSolverResult(result);
            return _runner._writer.OfflineSolverMetrics;
        }
    }

    private sealed partial class ScenarioBuilder
    {
        /// <summary>生成场景解析结果；宿主自己做 Resolve/Apply，所以要能写进来。</summary>
        internal ResolvedGeneratedCombatScenario? OfflineGeneratedScenario
        {
            get => _generatedScenario;
            set => _generatedScenario = value;
        }

        internal IDisposable? OfflineBeginSetupChoices() => BeginGeneratedSetupChoices();

        internal void OfflinePrepareStartingRelics(Player player) => PrepareGeneratedStartingRelics(player);

        internal Task OfflinePrepareAscendersBaneAsync(RunState runState, Player player)
            => PrepareGeneratedAscendersBaneAsync(runState, player);

        internal void OfflinePreparePotionSlots(Player player) => PrepareGeneratedPotionSlots(player);

        internal void OfflineCaptureLoadout(RunState runState, Player player)
            => CaptureGeneratedLoadout(runState, player);

        internal void OfflineCaptureOpening(CombatState combat, Player player)
            => CaptureGeneratedOpening(combat, player);
    }

    private sealed partial class Writer
    {
        internal UnattendedSolverMetrics? OfflineSolverMetrics => _solverMetrics;
    }
}
