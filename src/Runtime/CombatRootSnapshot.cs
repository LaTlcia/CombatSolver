using System.Diagnostics;
using System.Collections.Frozen;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Rooms;
using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal readonly record struct SearchablePotionSlotSnapshot(
    int Slot,
    string PotionId,
    int StrategicHpCost);

internal sealed class CombatRootSnapshot
{
    private CombatPredictionSimulator _rootSimulator;

    internal bool SupportsLocalLanes => PlayerCount == 1 && CapturedRunModSubscriberCount == 0 &&
        CapturedCombatModSubscriberCount == 0 && !CapturedBaseLibCardModifiers &&
        ((SimulatedCombatState)_rootSimulator.State.CombatState).AdaptedOnPlay == null;

    // Only the caller forks this source during admission. Each lane subsequently
    // owns a different simulator including its lazy caches and COW wrappers.
    internal CombatRootSnapshot ForkForLane()
    {
        var lane = (CombatRootSnapshot)MemberwiseClone();
        lane._rootSimulator = ForkSimulator();
        return lane;
    }

    public Player PlayerIdentity { get; }
    public IReadOnlyList<Creature> Enemies { get; }
    public IntentForecast Forecast { get; }
    public LiveCombatStamp LiveStamp { get; }
    public ContinuationStamp ContinuationStamp { get; }
    public int PlayerCount { get; }
    public int StartTurnNumber { get; }
    public int TotalFloor { get; }
    public int InitialPlayerHp { get; }
    public int InitialPlayerMaxHp { get; }
    internal bool RootMaxHpIsCeiling { get; private init; }
    public int InitialBrightestFlameMaxHpSpent
        => ((SimulatedCombatState)_rootSimulator.State.CombatState).BrightestFlameMaxHpSpent;
    public int PotionSlotCount { get; }
    public IReadOnlyList<SearchablePotionSlotSnapshot> SearchablePotions { get; }
    public int SearchablePotionCount { get; }
    public int? MinimumSearchablePotionStrategicCost { get; }
    public int ZeroCostSearchablePotionCount { get; }
    public ulong InitialAliveEnemyMask { get; }
    public CombatSide CurrentSide { get; }
    public PlayerTurnPhase PlayerPhase { get; }
    // Only a settled Play root can provide authoritative first-action filters.
    // Start has a different hand and energy, and later prefixes own all legality.
    private (CardModel Card, Creature? Target)[]? PlayableAtCapture { get; init; }

    internal bool AllowsFirstTarget(CardModel original, Creature? target)
    {
        if (PlayableAtCapture == null) return true;
        foreach (var pair in PlayableAtCapture)
            if (ReferenceEquals(pair.Card, original) && ReferenceEquals(pair.Target, target)) return true;
        return false;
    }
    public RoomType? EncounterRoomType { get; }
    public BossHpRelief BossHpRelief { get; }
    public bool IsActEndingBoss => BossHpRelief != BossHpRelief.None;
    public double CaptureElapsedMilliseconds { get; }
    public int CapturedCardCount { get; }
    public IReadOnlySet<string> PlayerCardIds { get; }
    /// <summary>Conservative recovery metadata for portfolio stopping, not a bound on all future healing.</summary>
    public bool HasVisibleHealingSource { get; }
    public bool HasOnlyPostCombatHealing { get; }
    public string HealingBoundCertificationReason { get; }
    public string? HealingBoundCertificationSourceId { get; }
    public bool CanCertifyRemainingHealing { get; }
    internal bool UsesComponentHealingCertificate { get; }
    internal string? ComponentHealingRejection { get; }
    // Expanded proof belongs to pruning. Original certificate flags and root
    // bounds above retain their existing scheduling and audit responsibilities.
    internal string? PruningComponentHealingRejection { get; }
    internal bool UsesPruningComponentHealingCertificate => PruningComponentHealingRejection is null;
    internal int InitialPruningHealingUpperBound { get; }
    public bool UsesKnownNativeHealingPolicy { get; }
    internal GrowthValues InitialGrowthRewards
        => ((SimulatedCombatState)_rootSimulator.State.CombatState).GrowthRewards;
    internal GrowthValues? ExhaustingGrowthUpperBound { get; }
    /// <summary>Root card/power/potion healing bound, excluding fixed post-combat healing.</summary>
    public int InitialRemainingHealingUpperBound { get; }
    public CombatHistoryDependencies HistoryDependencies { get; }
    internal CombatRulesSnapshot Rules => ((SimulatedCombatState)_rootSimulator.State.CombatState).Rules;
    internal bool ExactEndgameCallbacksReviewed { get; private init; }
    public int CapturedPowerCount { get; }
    public int CapturedHookListenerCount { get; }
    public int CapturedRunModSubscriberCount { get; }
    public int CapturedCombatModSubscriberCount { get; }
    public bool CapturedBaseLibCardModifiers { get; }
    public bool HasUnusedCardReplayAllocator { get; }
    public bool HasRenewablePotionShapedRock { get; }
    public PostCombatRelicHealProfile PostCombatRelicHeal { get; }
    public PotionRewardOutlook PotionRewardOutlook { get; }
    internal HookLayoutCacheStatistics HookLayoutCacheStatistics
        => ((SimulatedCombatState)_rootSimulator.State.CombatState).HookLayoutCacheStatistics;
    internal HookListenerSegmentStatistics HookListenerSegmentStatistics
        => ((SimulatedCombatState)_rootSimulator.State.CombatState).HookListenerSegmentStatistics;

    private CombatRootSnapshot(
        Player playerIdentity,
        IReadOnlyList<Creature> enemies,
        IntentForecast forecast,
        LiveCombatStamp liveStamp,
        ContinuationStamp continuationStamp,
        CombatPredictionSimulator rootSimulator,
        int playerCount,
        int startTurnNumber,
        int totalFloor,
        int initialPlayerHp,
        int initialPlayerMaxHp,
        int potionSlotCount,
        IReadOnlyList<SearchablePotionSlotSnapshot> searchablePotions,
        ulong initialAliveEnemyMask,
        CombatSide currentSide,
        PlayerTurnPhase playerPhase,
        RoomType? encounterRoomType,
        BossHpRelief bossHpRelief,
        double captureElapsedMilliseconds,
        int capturedCardCount,
        IReadOnlySet<string> playerCardIds,
        bool hasVisibleHealingSource,
        StrategicHpRecoveryBoundAssessment healingBoundAssessment,
        CombatHistoryDependencies historyDependencies,
        int capturedPowerCount,
        int capturedHookListenerCount,
        int capturedRunModSubscriberCount,
        int capturedCombatModSubscriberCount,
        bool capturedBaseLibCardModifiers,
        bool hasUnusedCardReplayAllocator,
        bool hasRenewablePotionShapedRock,
        PostCombatRelicHealProfile postCombatRelicHeal,
        PotionRewardOutlook potionRewardOutlook)
    {
        PlayerIdentity = playerIdentity;
        Enemies = enemies;
        Forecast = forecast;
        LiveStamp = liveStamp;
        ContinuationStamp = continuationStamp;
        _rootSimulator = rootSimulator;
        PlayerCount = playerCount;
        StartTurnNumber = startTurnNumber;
        TotalFloor = totalFloor;
        InitialPlayerHp = initialPlayerHp;
        InitialPlayerMaxHp = initialPlayerMaxHp;
        PotionSlotCount = potionSlotCount;
        SearchablePotions = searchablePotions;
        SearchablePotionCount = searchablePotions.Count;
        MinimumSearchablePotionStrategicCost = searchablePotions.Count == 0
            ? null
            : searchablePotions.Min(potion => potion.StrategicHpCost);
        ZeroCostSearchablePotionCount = searchablePotions.Count(potion =>
            potion.StrategicHpCost == 0);
        InitialAliveEnemyMask = initialAliveEnemyMask;
        CurrentSide = currentSide;
        PlayerPhase = playerPhase;
        EncounterRoomType = encounterRoomType;
        BossHpRelief = bossHpRelief;
        CaptureElapsedMilliseconds = captureElapsedMilliseconds;
        CapturedCardCount = capturedCardCount;
        PlayerCardIds = playerCardIds;
        HasVisibleHealingSource = hasVisibleHealingSource;
        HasOnlyPostCombatHealing = healingBoundAssessment.IsCertified;
        HealingBoundCertificationReason = healingBoundAssessment.Reason;
        HealingBoundCertificationSourceId = healingBoundAssessment.BlockingSourceId;
        ComponentHealingRejection = StrategicHpRecoveryBound.ComponentHealingRejection(rootSimulator, playerIdentity);
        UsesComponentHealingCertificate = ComponentHealingRejection is null;
        CanCertifyRemainingHealing = UsesComponentHealingCertificate
            || StrategicHpRecoveryBound.CanCertifyRemainingHealingEnvironment(rootSimulator, playerIdentity);
        UsesKnownNativeHealingPolicy = StrategicHpRecoveryBound.CanUseKnownNativeHealingPolicy(
            rootSimulator, playerIdentity);
        ExhaustingGrowthUpperBound = ResourceIncumbentPolicy.CaptureExhaustingGrowthUpperBound(
            rootSimulator, playerIdentity);
        InitialRemainingHealingUpperBound = CanCertifyRemainingHealing
            ? UsesComponentHealingCertificate
                ? StrategicHpRecoveryBound.ComponentHealingUpperBound(rootSimulator, playerIdentity, postCombatHeal: 0)
                : StrategicHpRecoveryBound.RemainingHealingUpperBound(rootSimulator, playerIdentity, postCombatHeal: 0)
            : int.MaxValue;
        PruningComponentHealingRejection = ComponentHealingRejection is null ? null
            : StrategicHpRecoveryBound.ComponentHealingRejection(rootSimulator, playerIdentity,
                useReviewedSources: true);
        InitialPruningHealingUpperBound = UsesComponentHealingCertificate ? InitialRemainingHealingUpperBound
            : UsesPruningComponentHealingCertificate
                ? StrategicHpRecoveryBound.ComponentHealingUpperBound(rootSimulator, playerIdentity,
                    postCombatHeal: 0, useReviewedSources: true)
                : int.MaxValue;
        HistoryDependencies = historyDependencies;
        CapturedPowerCount = capturedPowerCount;
        CapturedHookListenerCount = capturedHookListenerCount;
        CapturedRunModSubscriberCount = capturedRunModSubscriberCount;
        CapturedCombatModSubscriberCount = capturedCombatModSubscriberCount;
        CapturedBaseLibCardModifiers = capturedBaseLibCardModifiers;
        HasUnusedCardReplayAllocator = hasUnusedCardReplayAllocator;
        HasRenewablePotionShapedRock = hasRenewablePotionShapedRock;
        PostCombatRelicHeal = postCombatRelicHeal;
        PotionRewardOutlook = potionRewardOutlook;
    }

    public static CombatRootSnapshot Capture(CombatState state, bool predictPotionReward = false)
        => CaptureCore(state, predictPotionReward, SolverWeights.SetupValueHorizonTurns);

    // Team search rolls future intents from the actual successor state, including deaths and stuns.
    internal static CombatRootSnapshot CaptureTeam(CombatState state) => CaptureCore(state, false, 1);

    private static CombatRootSnapshot CaptureCore(CombatState state, bool predictPotionReward, int forecastRounds)
    {
        if (!NGame.IsMainThread())
            throw new InvalidOperationException("Combat root snapshot must be captured on the main thread.");
        Engine.InCombat.Mirrors.Hooks.TurnEnd.AfterSideTurnEndLateMirrors.Seal();
        Engine.InCombat.Mirrors.Hooks.TurnStart.BeforeSideTurnStartMirrors.Seal();
        Engine.InCombat.Mirrors.Hooks.TurnStart.BeforeHandDrawMirrors.Seal();
        Engine.InCombat.Mirrors.Hooks.AfterCreatureAddedMirrors.Seal();
        Engine.InCombat.Mirrors.Hooks.TurnStart.AfterPlayerTurnStartMirrors.Seal();
        Engine.InCombat.Mirrors.Hooks.TurnEnd.ExtraTurnMirrors.Seal();
        Stopwatch stopwatch = Stopwatch.StartNew();

        PredictionModPatchAudit.ValidateMonsterModels(state.Enemies.Select(enemy => enemy.Monster).OfType<MonsterModel>());

        PowerDynamicVarWarmup.EnsureMaterialized(state);
        CardDynamicVarWarmup.EnsureMaterialized(state);

        // Listener enumeration and third-party owner discovery are part of root capture.
        // Take the baseline first so any semantic mutation in those callbacks is rejected by
        // the existing after-capture stamp without paying for another full serialization.
        ContinuationStamp continuationBefore = ContinuationStamp.CaptureLive(state);
        LiveCombatStamp liveBefore = LiveCombatStamp.FromContinuation(continuationBefore);

        Player player = LocalContext.GetMe(state)
            ?? throw new InvalidOperationException("找不到本地玩家。");
        PlayerCombatState playerState = player.PlayerCombatState
            ?? throw new InvalidOperationException("玩家没有战斗状态。");
        AbstractModel[] liveCombatHookListeners = state.IterateHookListeners().ToArray();
        if (liveCombatHookListeners.Any(PredictionModModelSupport.IsBaseLibCardModifier))
        {
            PredictionModModelSupport.RegisterBaseLibCardModifierOwners(
                state.Players
                    .Where(candidate => candidate.PlayerCombatState != null)
                    .SelectMany(candidate => candidate.PlayerCombatState!.AllCards));
        }
        IntentForecast forecast = IntentForecaster.Build(state, forecastRounds);

        SimulatedCombatState simulatedCombat = new(state, liveCombatHookListeners);
        CombatPredictionSimulator simulator = new(simulatedCombat);
        ContinuationStamp projected = ContinuationStamp.CapturePredicted(
            player,
            simulator,
            playerState.TurnNumber,
            forecast,
            playerState.TurnNumber);
        bool hasUnusedCardReplayAllocator = simulatedCombat.RelicsOf(player)
            .OfType<ThrowingAxe>()
            .Any(relic => !relic.IsMelted && !relic._usedThisCombat);
        bool hasRenewablePotionShapedRock = simulatedCombat.RelicsOf(player)
            .OfType<PetrifiedToad>()
            .Any(relic => !relic.IsMelted);
        PostCombatRelicHealProfile postCombatRelicHeal = CapturePostCombatRelicHeal(
            simulatedCombat.RelicsOf(player));
        PotionRewardOutlook potionRewardOutlook = predictPotionReward
            ? PotionRewardOutlook.Capture(player, state, simulatedCombat.RelicsOf(player))
            : PotionRewardOutlook.None;
        SearchablePotionSlotSnapshot[] searchablePotions = player.PotionSlots
            .Select((potion, slot) => (Potion: potion, Slot: slot))
            .Where(item => item.Potion != null && PotionOnUseSupport.CanSearch(item.Potion))
            .Select(item => new SearchablePotionSlotSnapshot(
                item.Slot,
                item.Potion!.Id.Entry,
                PotionUsePolicy.StrategicHpCost(
                    item.Potion,
                    hasRenewablePotionShapedRock)))
            .ToArray();
        // Card/Power variables were materialized above; potion metadata is also
        // inspected on the main thread. Minion healing deliberately preserves auditing.
        bool hasVisibleHealingSource = playerState.AllCards.Any(card => HasHealingVariables(card.DynamicVars))
            || player.Creature.Powers.Any(power => power is RegenPower
                || HasHealingVariables(power.DynamicVars))
            || player.PotionSlots.Any(potion => potion != null && PotionOnUseSupport.CanSearch(potion)
                && HasHealingVariables(potion.DynamicVars));
        StrategicHpRecoveryBoundAssessment healingBoundAssessment =
            StrategicHpRecoveryBound.Assess(simulator, player);
        if (!string.Equals(
                continuationBefore.StateText,
                projected.StateText,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Combat root projection differs from the captured live state: " +
                continuationBefore.DescribeFirstDifference(projected));
        }

        List<(CardModel Card, Creature? Target)>? playable = null;
        if (state.Players.Count == 1 && state.CurrentSide == CombatSide.Player && playerState.Phase == PlayerTurnPhase.Play)
        {
            playable = [];
            var targets = state.Creatures.ToArray();
            foreach (var card in playerState.Hand.Cards)
            {
                if (card.CanPlayTargeting(null)) playable.Add((card, null));
                foreach (var target in targets)
                    if (card.CanPlayTargeting(target)) playable.Add((card, target));
            }
        }
        ContinuationStamp continuationAfter = ContinuationStamp.CaptureLive(state);
        LiveCombatStamp liveAfter = LiveCombatStamp.FromContinuation(continuationAfter);
        if (!string.Equals(liveBefore.StateText, liveAfter.StateText, StringComparison.Ordinal)
            || !string.Equals(
                continuationBefore.StateText,
                continuationAfter.StateText,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Combat state changed while the root snapshot was being captured.");
        }

        ulong aliveEnemyMask = 0;
        for (int index = 0; index < state.Enemies.Count; index++)
        {
            if (state.Enemies[index].IsAlive)
                aliveEnemyMask |= 1UL << index;
        }
        int cardCount = state.Players
            .Where(candidate => candidate.PlayerCombatState != null)
            .Sum(candidate => candidate.PlayerCombatState!.AllCards.Count());
        IReadOnlySet<string> playerCardIds = playerState.Hand.Cards
            .Concat(playerState.DrawPile.Cards)
            .Concat(playerState.DiscardPile.Cards)
            .Select(card => card.Id.Entry)
            .ToFrozenSet(StringComparer.Ordinal);
        int powerCount = state.Creatures.Sum(creature => creature.Powers.Count);
        CombatHistoryDependencies historyDependencies = CombatHistoryCounterKey.Capture(
                playerState.AllCards.Cast<AbstractModel>().Concat(liveCombatHookListeners)
                    .Concat(player.PotionSlots.OfType<AbstractModel>()),
                simulatedCombat.RootRunModSubscriberCount != 0
                    || simulatedCombat.RootCombatModSubscriberCount != 0
                    || simulatedCombat.RootHasBaseLibCardModifiers
                    || simulatedCombat.AdaptedOnPlay is not null);
        bool exactEndgameCallbacksReviewed = state.Players.Count == 1 && state.Enemies.Count is 1 or 2
            && cardCount is > 0 and <= 128 && powerCount == 0 && player.PotionSlots.All(p => p == null)
            && playerState.AllCards.All(c => c is MegaCrit.Sts2.Core.Models.Cards.Burn
                or MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad or MegaCrit.Sts2.Core.Models.Cards.DefendIronclad
                or MegaCrit.Sts2.Core.Models.Cards.PommelStrike)
            && ExactEndgameHost.IsReviewed(state, playerState.AllCards);
        stopwatch.Stop();

        return new CombatRootSnapshot(
            player,
            Array.AsReadOnly(state.Enemies.ToArray()),
            forecast,
            liveBefore,
            continuationBefore,
            simulator,
            state.Players.Count,
            playerState.TurnNumber,
            state.RunState.TotalFloor,
            player.Creature.CurrentHp,
            player.Creature.MaxHp,
            player.PotionSlots.Count,
            Array.AsReadOnly(searchablePotions),
            aliveEnemyMask,
            state.CurrentSide,
            playerState.Phase,
            state.Encounter?.RoomType,
            ActEndingBossPolicy.ResolveHpRelief(state),
            stopwatch.Elapsed.TotalMilliseconds,
            cardCount,
            playerCardIds,
            hasVisibleHealingSource,
            healingBoundAssessment,
            historyDependencies,
            powerCount,
            simulatedCombat.RootHookListenerCount,
            simulatedCombat.RootRunModSubscriberCount,
            simulatedCombat.RootCombatModSubscriberCount,
            simulatedCombat.RootHasBaseLibCardModifiers,
            hasUnusedCardReplayAllocator,
            hasRenewablePotionShapedRock,
            postCombatRelicHeal,
            potionRewardOutlook)
        {
            PlayableAtCapture = playable?.ToArray(),
            ExactEndgameCallbacksReviewed = exactEndgameCallbacksReviewed,
            // Feed and Fruit Juice cannot be generated in combat on this native build.
            // Scan every pile, including stolen/returning cards and the permanent deck.
            RootMaxHpIsCeiling = typeof(CombatState).Module.ModuleVersionId == ExactEndgameHost.Game
                && simulatedCombat.RootRunModSubscriberCount == 0 && simulatedCombat.RootCombatModSubscriberCount == 0
                && simulatedCombat.AdaptedOnPlay == null && !simulatedCombat.RootHasBaseLibCardModifiers
                && liveCombatHookListeners.All(m => m.GetType().Assembly == typeof(CardModel).Assembly)
                && playerState.AllCards.Concat(player.Deck.Cards).All(c => c is not MegaCrit.Sts2.Core.Models.Cards.Feed
                    && c.GetType().Assembly == typeof(CardModel).Assembly)
                && !simulatedCombat.HasPendingReturningCards
                && !simulatedCombat.EffectivePowers().OfType<SwipePower>().Any(p => p.StolenCard != null)
                && player.PotionSlots.All(p => p == null || p is not MegaCrit.Sts2.Core.Models.Potions.FruitJuice
                    && p.GetType().Assembly == typeof(CardModel).Assembly)
                && !simulatedCombat.RelicsOf(player).Any(r => !r.IsMelted && r is DragonFruit or DarkstonePeriapt),
        };
    }

    private static bool HasHealingVariables(DynamicVarSet variables)
        => variables.TryGetValue("Heal", out _)
            || variables.TryGetValue("HealPercent", out _)
            || variables.TryGetValue("RegenPower", out _);

    /// <summary>
    /// Reads how much HP the player's relics will restore once this fight is won.
    /// </summary>
    /// <remarks>
    /// Melted relics are dropped from the hook listener list by the game, so they heal nothing. The heal
    /// amounts come from the live models rather than hard-coded constants so a data-layer rebalance of these
    /// relics is followed without a code change here.
    /// </remarks>
    private static PostCombatRelicHealProfile CapturePostCombatRelicHeal(
        IEnumerable<RelicModel> relics)
    {
        int unconditionalHeal = 0;
        int woundedHeal = 0;
        int woundedHpPercent = 0;
        foreach (RelicModel relic in relics)
        {
            if (relic.IsMelted)
                continue;
            switch (relic)
            {
                case BurningBlood or BlackBlood:
                    unconditionalHeal += relic.DynamicVars.Heal.IntValue;
                    break;
                case MeatOnTheBone:
                    woundedHeal += relic.DynamicVars.Heal.IntValue;
                    woundedHpPercent = Math.Max(
                        woundedHpPercent,
                        relic.DynamicVars[MeatOnTheBone._hpThresholdKey].IntValue);
                    break;
            }
        }
        return new PostCombatRelicHealProfile(unconditionalHeal, woundedHeal, woundedHpPercent);
    }

    public CombatPredictionSimulator ForkSimulator() => _rootSimulator.Fork();
}
