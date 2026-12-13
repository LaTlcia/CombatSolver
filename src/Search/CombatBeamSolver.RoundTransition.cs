using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Entities.Creatures;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private SearchBoundaryReason AdvanceRoundPlayerStart(
        CombatPredictionSimulator simulator,
        SimulatedCombatState simulatedCombat,
        SimPlayerCombatState playerState,
        int roundIndex,
        ISet<uint> processedEnemyDeaths,
        ref int shufflesCrossed,
        bool takingExtraTurn,
        RoundReplayCheckpointCapture? capture = null)
    {
        simulatedCombat.SetActionChoiceTiming(PlanChoiceTiming.PlayerTurnStart);
        using SearchMeasurementScope _ = _run.Performance.Measure(SearchMetricPhase.RoundPlayerStart);
        if (!StartPlayerSide(simulator, simulatedCombat, [_player], takingExtraTurn, out var participants) ||
            !ResetPlayerEnergy(simulator, simulatedCombat, playerState, _player))
            return SearchBoundaryReason.PendingChoice;
        var progress = new PlayerStartProgress(_player, participants, _startTurnNumber + roundIndex + 1,
            rootSetup: false, takingExtraTurn, processedEnemyDeaths, shufflesCrossed, simulator.ShuffleEventCount);
        SearchBoundaryReason result = ContinuePlayerStart(simulator, simulatedCombat, progress,
            PlayerStartStage.BeforeHand, this, capture, _run.Performance);
        shufflesCrossed = progress.ShufflesCrossed;
        return result;
    }

    internal static bool StartTeamPlayerTurn(CombatPredictionSimulator simulator, SimulatedCombatState combat,
        IReadOnlyList<Player> starting, bool extraTurn, ISet<uint> deaths, bool sidePrepared = false)
    {
        Creature[] creatures;
        // A real SetupPlayerTurn prefix is after side reset, block clears and
        // turn-counter advancement. Re-entering StartPlayerSide would do all three twice.
        if (sidePrepared) creatures = extraTurn ? starting.Select(p => p.Creature).ToArray() : combat.Allies.ToArray();
        else if (!StartPlayerSide(simulator, combat, starting, extraTurn, out creatures)) return false;
        var living = starting.Where(p => simulator.State.GetCreature(p.Creature).IsAlive).ToArray();
        var responses = new TeamTurnStartResponses(deaths);
        foreach (var player in living)
        {
            var state = simulator.State.GetPlayerCombatState(player);
            state.Phase = PlayerTurnPhase.Start;
            if (!ResetPlayerEnergy(simulator, combat, state, player)) return false;
            combat.PrepareBeforeHandDraw(simulator, player, combat.ActiveExecutionChoices);
            if (combat.HasPendingChoice)
            {
                if (!responses.Park(simulator, combat, player, TeamResumePoint.BeforeHand)) return false;
                continue;
            }
            if (!ContinueTeamSetup(simulator, combat, player, responses, TeamResumePoint.BeforeHand)) return false;
        }
        if (!combat.TriggerSideTurnStart(simulator, CombatSide.Player, creatures, true, extraTurn) ||
            !CorePowerSupport.ApplyEnemyDeathPowers(simulator, combat, combat.KnownEnemies, deaths)) return false;
        foreach (var player in living)
        {
            EnchantmentLifecycleSupport.TriggerAfterTurnStartOrbs(simulator, player);
            if (combat.HasPendingChoice) return false;
        }
        foreach (var player in living)
            if (!responses.IsWaiting(player) && !ContinueTeamSetup(simulator, combat, player, responses,
                TeamResumePoint.AfterPlayerStart, sideStarted: true)) return false;
        return responses.Publish(simulator, combat);
    }

    // SetupPlayerTurn and RunAutoPrePlayPhase share the native seat's choice context.
    // A resumed setup runs its own tail after the global side/orb barrier, once only.
    internal static bool ContinueTeamSetup(CombatPredictionSimulator simulator, SimulatedCombatState combat,
        Player player, TeamTurnStartResponses responses, TeamResumePoint completed, bool sideStarted = false)
    {
        var cursor = combat.ActiveExecutionChoices;
        if (completed == TeamResumePoint.BeforeHand)
        {
            PowerLifecycleSupport.ResolvePowerAmountChanges(simulator, combat);
            if (combat.HasPendingChoice) return false;
            int count = PersistentPowerSupport.ConsumeModifiedHandDraw(combat, player, CombatManager.baseHandDrawCount);
            if (combat.GetPlayerTurnNumber(player) == 1)
                count = PrepareFirstHandDraw(simulator, combat, player, count);
            int start = simulator.History.Entries.Count;
            using (combat.BeginCardExecutionScope(responses.Deaths))
                simulator.Draw(player, count, fromHandDraw: true);
            TriggeredPowerSupport.CompensateHistorySince(simulator, combat, start);
            if (combat.HasPendingChoice) return responses.Park(simulator, combat, player, TeamResumePoint.HandDraw);
            completed = TeamResumePoint.HandDraw;
        }
        if (completed == TeamResumePoint.HandDraw)
        {
            using (combat.BeginCardExecutionScope(responses.Deaths))
                combat.TriggerAfterPlayerTurnStart(simulator, player.Creature, cursor);
            if (combat.HasPendingChoice) return responses.Park(simulator, combat, player, TeamResumePoint.AfterPlayerStart);
            completed = TeamResumePoint.AfterPlayerStart;
        }
        if (sideStarted && completed == TeamResumePoint.AfterPlayerStart)
        {
            // A parked seat can finish AfterPlayerTurnStart after the shared
            // TriggerSideTurnStart has already dispatched power changes. Resolve
            // its own tail before automatic plays or the next seat's response.
            PowerLifecycleSupport.ResolvePowerAmountChanges(simulator, combat);
            if (combat.HasPendingChoice)
            {
                // The amount-change listener loop has no continuation frame.
                simulator.RejectExecutionContinuation();
                return responses.Park(simulator, combat, player, TeamResumePoint.AfterPlayerStart);
            }
            if (!simulator.State.GetCreature(player.Creature).IsAlive) return true;
            combat.TriggerAutoPrePlayEarly(simulator, player, combat.GetPlayerTurnNumber(player), cursor, responses.Deaths);
            if (combat.HasPendingChoice) return responses.Park(simulator, combat, player, TeamResumePoint.AutoPrePlay);
        }
        return true;
    }

    private static bool StartPlayerSide(CombatPredictionSimulator simulator, SimulatedCombatState combat,
        IReadOnlyList<Player> starting, bool extraTurn, out Creature[] participants)
    {
        combat.CurrentSide = CombatSide.Player;
        if (!extraTurn) combat.RoundNumber++;
        // Vanilla freezes the side before callbacks. Extra turns include only their selected players.
        participants = extraTurn ? starting.Select(p => p.Creature).ToArray() : combat.Allies.ToArray();
        foreach (var player in starting) combat.AdvancePlayerTurn(player);
        foreach (var creature in participants) combat.BeginSideTurn(creature);
        combat.SnapshotPowerAmountsAtTurnStart(participants);
        if (!Engine.InCombat.Mirrors.HookMirrors.BeforeSideTurnStart(simulator, CombatSide.Player, participants))
            return false;
        foreach (var creature in participants) TeamRoundTransition.ClearBlock(simulator, combat, creature);
        foreach (var creature in participants)
            if (!CorePowerSupport.TriggerAfterBlockCleared(simulator, combat, creature)) return false;
        return true;
    }

    private static bool ResetPlayerEnergy(CombatPredictionSimulator simulator, SimulatedCombatState simulatedCombat,
        SimPlayerCombatState playerState, Player player)
    {
        if (PersistentRelicSupport.ShouldPlayerResetEnergy(simulatedCombat, player))
            playerState.LoseEnergy(playerState.Energy);
        playerState.GainEnergy(PersistentPowerSupport.GetModifiedMaxEnergy(simulatedCombat, player)
            + simulatedCombat.ConsumeEnergyNextTurn(player));
        if (simulatedCombat.HasPendingChoice
            || !PersistentPowerSupport.TriggerAfterEnergyReset(simulator, simulatedCombat, player))
        {
            return false;
        }
        TurnStartRelicSupport.TriggerAfterEnergyReset(simulator, simulatedCombat, player);
        if (simulatedCombat.HasPendingChoice)
            return false;
        TurnStartRelicSupport.TriggerAfterEnergyResetLate(simulator, simulatedCombat, player);
        if (simulatedCombat.HasPendingChoice)
            return false;
        return true;
    }

    private RoundReplayCheckpoint? _roundReplayCheckpoint;

    internal int VerifyRoundReplayCheckpointForTesting(
        bool learnFromProbe = false, bool handDrawShuffle = false)
    {
        SimulationSnapshot rootSnapshot = Replay([]);
        SearchNode parent = new(null, 0, rootSnapshot.PotionUseCount,
            rootSnapshot.PotionStrategicCost, rootSnapshot.Turn, SearchRouteTraits.None,
            0, rootSnapshot.Score, rootSnapshot.StateKey, rootSnapshot.HasRisk,
            rootSnapshot.BoundaryReason, false, null, rootSnapshot,
            CombatProgressState.Capture(rootSnapshot));
        ContinuationStamp parentBefore = CaptureDiagnosticContinuation(rootSnapshot);
        using RoundReplayCheckpointCapture capture = new(parent);
        SimulationSnapshot? probe = null;
        try
        {
            PlanAction endTurn = new(PlanActionKind.EndTurn, parent.Turn);
            if (learnFromProbe || handDrawShuffle)
            {
                using RoundReplayCheckpointCapture discovery = new(parent);
                SimulationSnapshot first = ReplayAction(parent, endTurn, roundCheckpointCapture: discovery);
                try
                {
                    bool reachedExpectedPoint = handDrawShuffle
                        ? discovery.ReachedHandDrawShuffle && !discovery.ReachedStablePrefix
                        : discovery.ReachedStablePrefix;
                    if (discovery.HasCheckpoint || !reachedExpectedPoint
                        || first.BoundaryReason != SearchBoundaryReason.PendingChoice)
                        throw new InvalidOperationException("Adaptive prefix fixture did not learn from the expected uncached choice.");
                    discovery.ObservePendingChoice(this,
                        ((SimulatedCombatState)first.Simulator.State.CombatState).PendingTurnStartChoice?.SourceId);
                }
                finally { first.ReleaseSimulator(); }
            }
            if (handDrawShuffle)
            {
                var withoutSource = (CombatPredictionSimulator)rootSnapshot.Simulator.Fork();
                var withoutSourceCombat = (SimulatedCombatState)withoutSource.State.CombatState;
                withoutSourceCombat.SetAmount<StratagemPower>(_player.Creature, 0);
                using RoundReplayCheckpointCapture inactive = new(parent);
                inactive.CaptureBeforeHandDraw(this, withoutSource, withoutSourceCombat,
                    new TurnStartChoiceCursor(null), new PlayerStartProgress(_player, [_player.Creature],
                        parent.Turn, false, false, new ForkableSet<uint>(), 0, 0) { DrawCount = 5, WillShuffle = true });
                if (inactive.HasCheckpoint)
                    throw new InvalidOperationException("Inactive shuffle-choice source displaced the post-draw prefix.");
            }
            probe = ReplayAction(parent, endTurn, roundCheckpointCapture: capture);
            using RoundReplayCheckpoint checkpoint = capture.Take()
                ?? throw new InvalidOperationException("Round prefix fixture did not capture a checkpoint.");
            if (checkpoint.HandDrawCount.HasValue != handDrawShuffle)
                throw new InvalidOperationException("Round prefix fixture captured the wrong continuation point.");
            SimulatedCombatState combat = (SimulatedCombatState)probe.Simulator.State.CombatState;
            var request = combat.PendingTurnStartChoice
                ?? throw new InvalidOperationException("Round prefix fixture did not reach a turn-start choice.");
            CardChoiceSpec spec = TurnStartChoiceSupport.BuildPendingSpec(
                (CombatPredictionSimulator)probe.Simulator, combat, _player);
            var choices = CardChoiceSupport.BuildChoices(spec, displayNames,
                _profile.MaxPileChoiceBranchesPerAction, _profile.MaxHandChoiceBranchesPerAction);
            int checkedBranches = 0;
            // Revisit the first sibling after all other writes to expose shared mutable state.
            foreach (var choice in choices.Concat(choices.Take(1)))
            {
                PlanAction action = endTurn with { TurnStartChoices = [choice with
                {
                    SourceId = request.SourceId, ContextId = request.ContextId, Timing = request.Timing,
                }] };
                SimulationSnapshot full = ReplayAction(parent, action);
                SimulationSnapshot? resumed = null;
                try
                {
                    _parallelActionReplayForkGate = new object();
                    _roundReplayCheckpoint = checkpoint;
                    resumed = ReplayAction(parent, action);
                    AssertIncrementalEquivalent(action, [action], resumed, full);
                    if (resumed.ShufflesCrossed != full.ShufflesCrossed
                        || resumed.Simulator.History.Entries.Count != full.Simulator.History.Entries.Count)
                        throw new InvalidOperationException("Round prefix history/shuffle accounting differs.");
                    checkedBranches++;
                }
                finally
                {
                    _parallelActionReplayForkGate = null;
                    _roundReplayCheckpoint = null;
                    resumed?.ReleaseSimulator();
                    full.ReleaseSimulator();
                }
            }
            if (checkedBranches < 3 || _run.RoundReplayPrefixReuses != checkedBranches
                || CaptureDiagnosticContinuation(rootSnapshot) != parentBefore)
                throw new InvalidOperationException("Round prefix sibling isolation/reuse was not proved.");
            return checkedBranches;
        }
        finally
        {
            probe?.ReleaseSimulator();
            rootSnapshot.ReleaseSimulator();
        }
    }

    // A checkpoint belongs to one admitted parent's EndTurn frontier. It is released only
    // after all replay producers and the ordered continuation have drained.
    private sealed class RoundReplayCheckpoint(
        SearchNode parent,
        CombatPredictionSimulator simulator,
        ForkableSet<uint> deaths,
        Creature[] participants,
        int shufflesCrossed,
        bool takingExtraTurn,
        bool sideTurnStartTriggeredEarly,
        int? handDrawCount = null) : IDisposable
    {
        private CombatPredictionSimulator? _simulator = simulator;
        private ForkableSet<uint>? _deaths = deaths;
        public Creature[] Participants { get; } = participants;
        public int ShufflesCrossed { get; } = shufflesCrossed;
        public int? HandDrawCount { get; } = handDrawCount;
        public bool TakingExtraTurn { get; } = takingExtraTurn;
        public bool SideTurnStartTriggeredEarly { get; } = sideTurnStartTriggeredEarly;
        public bool Matches(SearchNode candidate, PlanAction action)
            => ReferenceEquals(parent, candidate)
                && action.Kind == PlanActionKind.EndTurn
                && action.Turn == parent.Turn
                && action.TurnStartChoices is { Count: > 0 } choices
                && choices.All(choice => choice.Timing == PlanChoiceTiming.PlayerTurnStart
                    && (choice.Effect != PlanChoiceEffect.ApplyKnowledgeCurse || choice.Timing != PlanChoiceTiming.EnemyTurn));

        public ReplayForkSeed Fork(CombatBeamSolver owner, object gate, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                owner._run.ForkCount++;
                owner._run.RoundReplayPrefixReuses++;
                using var measure = owner._run.Performance.Measure(SearchMetricPhase.Fork);
                return new ReplayForkSeed(
                    (_simulator ?? throw new InvalidOperationException("Round checkpoint was released.")).Fork(),
                    (_deaths ?? throw new InvalidOperationException("Round checkpoint was released.")).Fork());
            }
        }

        public void Dispose()
        {
            _simulator = null;
            _deaths = null;
        }
    }

    private sealed class RoundReplayCheckpointCapture(SearchNode parent) : IDisposable
    {
        private RoundReplayCheckpoint? _checkpoint;
        public bool ReachedStablePrefix { get; private set; }
        public bool ReachedHandDrawShuffle { get; private set; }
        public bool HasCheckpoint => _checkpoint is not null;
        public void ObservePendingChoice(CombatBeamSolver owner, string? sourceId = null)
        {
            if (ReachedStablePrefix)
                owner._run.HasObservedPostDrawRoundChoice = true;
            else if (ReachedHandDrawShuffle && sourceId != null)
                (owner._run.ObservedHandDrawShuffleChoiceSources ??= new(StringComparer.Ordinal)).Add(sourceId);
        }
        public void CaptureBeforeHandDraw(CombatBeamSolver owner, CombatPredictionSimulator simulator,
            SimulatedCombatState combat, TurnStartChoiceCursor cursor,
            PlayerStartProgress progress)
        {
            if (!progress.WillShuffle || !simulator.IsInProgress || combat.PlayerTurnEndRequested
                || combat.HasPendingChoice)
                return;
            ReachedHandDrawShuffle = true;
            if (owner._run.ObservedHandDrawShuffleChoiceSources is not { Count: > 0 } sources)
                return;
            // Hints contain source identifiers only. Keep ordinary branches on the later
            // post-draw prefix when their observed choice-producing power is absent.
            IReadOnlyList<PowerModel> powers = combat.EffectivePowers();
            for (int index = 0; index < powers.Count; index++)
            {
                PowerModel power = powers[index];
                if (power.Amount > 0 && ReferenceEquals(power.Owner, owner._player.Creature)
                    && sources.Contains(power.Id.Entry))
                {
                    CaptureCore(owner, simulator, combat, cursor, progress, progress.DrawCount);
                    return;
                }
            }
        }
        public void Capture(CombatBeamSolver owner, CombatPredictionSimulator simulator,
            SimulatedCombatState combat, TurnStartChoiceCursor cursor,
            PlayerStartProgress progress)
        {
            if (!simulator.IsInProgress || combat.PlayerTurnEndRequested)
                return;
            ReachedStablePrefix = true;
            // A pre-draw prefix already covers this parent's earlier choice point.
            // Other duplicate captures still fail in CaptureCore.
            if (_checkpoint is { HandDrawCount: not null })
                return;
            // Keep the existing immediate reservation, and learn other sources from a
            // completed probe. Outside the existing reservation, a lane pays for no
            // copies until it has observed a post-draw choice.
            // Every copy still belongs to this parent; the hint never shares state.
            if (!owner._run.HasObservedPostDrawRoundChoice
                && combat.GetAmount<ToolsOfTheTradePower>(owner._player.Creature) <= 0)
                return;
            CaptureCore(owner, simulator, combat, cursor, progress, handDrawCount: null);
        }
        private void CaptureCore(CombatBeamSolver owner, CombatPredictionSimulator simulator,
            SimulatedCombatState combat, TurnStartChoiceCursor cursor,
            PlayerStartProgress progress, int? handDrawCount)
        {
            if (_checkpoint != null)
                throw new InvalidOperationException("Round prefix captured twice.");
            PlanChoiceTiming timing = combat.ActiveActionChoiceTiming;
            // This initial probe has no planned choices. All prefix commands have returned;
            // the original Fork assertions still check every engine and model transaction.
            combat.EndActionChoices();
            try
            {
                owner._run.ForkCount++;
                owner._run.RoundReplayPrefixCaptures++;
                using var measure = owner._run.Performance.Measure(SearchMetricPhase.Fork);
                var fork = simulator.ForkStableExecutionPrefix();
                _checkpoint = new(parent, fork, ((ForkableSet<uint>)progress.Deaths).Fork(), progress.Participants,
                    progress.ShufflesCrossed, progress.TakingExtraTurn, progress.SideStarted, handDrawCount);
            }
            finally
            {
                combat.BeginActionChoices(cursor);
                combat.SetActionChoiceTiming(timing);
            }
        }
        public RoundReplayCheckpoint? Take()
        {
            var result = _checkpoint;
            _checkpoint = null;
            return result;
        }
        public void Dispose()
        {
            _checkpoint?.Dispose();
            _checkpoint = null;
        }
    }

    private SearchBoundaryReason ResumeRoundPlayerStart(
        CombatPredictionSimulator simulator, SimulatedCombatState combat, int roundIndex,
        ISet<uint> deaths, ref int shufflesCrossed,
        IReadOnlyList<PlanCardChoice>? choices, RoundReplayCheckpoint checkpoint)
    {
        TurnStartChoiceCursor cursor = new(choices);
        combat.BeginActionChoices(cursor);
        combat.SetActionChoiceTiming(PlanChoiceTiming.PlayerTurnStart);
        try
        {
            using var measure = _run.Performance.Measure(SearchMetricPhase.RoundPlayerStart);
            var progress = new PlayerStartProgress(_player, checkpoint.Participants, _startTurnNumber + roundIndex + 1,
                rootSetup: false, checkpoint.TakingExtraTurn, deaths, shufflesCrossed, simulator.ShuffleEventCount)
            {
                SideStarted = checkpoint.SideTurnStartTriggeredEarly,
                DrawCount = checkpoint.HandDrawCount ?? 0,
                WillShuffle = checkpoint.HandDrawCount.HasValue,
            };
            SearchBoundaryReason result = ContinuePlayerStart(simulator, combat, progress,
                checkpoint.HandDrawCount.HasValue ? PlayerStartStage.Draw : PlayerStartStage.AfterPlayer,
                metrics: _run.Performance);
            shufflesCrossed = progress.ShufflesCrossed;
            return result;
        }
        finally
        {
            combat.EndActionChoices();
        }
    }
}
