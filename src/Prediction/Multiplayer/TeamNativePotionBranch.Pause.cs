using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

// Scalar diagnostics are optional. They carry neither a simulator nor a model reference.
internal sealed record TeamPausePosition(int Prefix, string Source, ulong Chooser, PlanChoiceTiming Timing,
    TeamResumePoint Point, int? NextListener, ulong[] Waiting, PredictionRngState[] Streams);

internal sealed partial class TeamNativePotionBranch
{
    internal PredictionRngState[] RngPosition()
    {
        var rng = Simulator.Rng;
        return [rng.ShuffleState, rng.CombatCardGenerationState, rng.CombatPotionGenerationState,
            rng.CombatCardSelectionState, rng.CombatEnergyCostsState, rng.CombatTargetsState,
            rng.CombatOrbGenerationState, rng.MonsterAiState, rng.NicheState,
            ..Combat.Players.Select(rng.NonCombatGenerationState)];
    }

    // Only one action's DFS frontier owns this seed. It never enters the settled
    // action cache or a battle state key. Siblings fork the seed, never one another.
    private sealed class Pause
    {
        private readonly TeamNativePotionBranch _seed;
        private readonly PredictionExecutionContinuation? _execution;
        private readonly PredictionRngState[] _streams;
        internal readonly TeamPendingResponse[] Responses;
        internal readonly TeamRoundTransition.Progress? Round;
        internal readonly PotionChoiceFrame? Potion;
        internal readonly int Prefix;

        internal Pause(TeamNativePotionBranch seed, int prefix, TeamPendingResponse[] responses,
            PredictionExecutionContinuation? execution, string source, TeamRoundTransition.Progress? round = null,
            PotionChoiceFrame? potion = null)
        {
            if ((execution == null) == (potion == null) || responses.Length == 0)
                throw new InvalidOperationException("Team pause lost its unique resume point.");
            _seed = seed;
            Prefix = prefix;
            Responses = responses;
            Round = round;
            Potion = potion;
            _execution = execution;
            _streams = seed.RngPosition();
            if (seed._cache?.PauseLog is { } log)
            {
                var seats = responses.Select(item => item.Request.Chooser!.Value).ToArray();
                foreach (var item in responses)
                {
                    var request = item.Request;
                    log.Add(new(prefix, request.SourceId.Length == 0 ? source : request.SourceId,
                        request.Chooser!.Value, request.Timing, item.Point, item.NextListener, seats, _streams));
                }
            }
        }

        internal TeamNativePotionBranch Fork(PlanCardChoice choice, out PredictionExecutionContinuation? copied)
        {
            if (!Responses.Any(item => item.Request.Chooser == choice.Chooser && item.Request.Effect == choice.Effect &&
                item.Request.Timing == choice.Timing && item.Request.ContextId == choice.ContextId &&
                item.Request.SourcePile == choice.SourcePile && item.Request.SourceId == choice.SourceId))
                throw new InvalidPlannedChoiceBranchException("多人选牌的席位、来源或阶段与暂停点不一致。");
            _seed._cache?.RecordResume();
            if (_execution == null)
            {
                copied = null;
                return _seed.Fork();
            }
            using PredictionForkContext context = new();
            var sim = _seed.Simulator.ForkExecutionContinuation(_execution, context, out copied);
            var deaths = (HashSet<uint>)SimulatedCombatState.ForkExecutionDeaths(_seed._deaths, context);
            _seed._cache?.RecordFork();
            return new(sim, _seed._names, _seed._ready, _seed._rootRules, deaths)
            {
                _extraPlayers = _seed._extraPlayers, _options = _seed._options, _cache = _seed._cache
            };
        }
    }

    private Pause? CaptureActionPause(TeamAction action, int prefix, TurnStartChoiceRequest request,
        PotionChoiceFrame? primary)
    {
        if (request.Chooser == null) return null;
        if (primary != null)
        {
            if (!Combat.CanCaptureStableChoicePrefix || !PotionChoiceContinuation.Supports(primary.Potion)) return null;
            Simulator.AssertForkable();
            return new(this, prefix, [new(request, TeamResumePoint.Potion, null)], null, action.ItemId, potion: primary);
        }
        var plan = Simulator.TakeExecutionContinuation();
        if (plan == null) return null;
        int? next = plan.Steps.Select(step => step.Frame.NextListener).FirstOrDefault(i => i.HasValue);
        return new(this, prefix, [new(request, action.Kind == "Potion" ? TeamResumePoint.Potion : TeamResumePoint.Card, next)],
            plan, action.ItemId);
    }

    private Pause? CaptureRoundPause(TeamRoundTransition.Progress progress, int prefix)
    {
        var queue = Simulator.CapturedExecutionFrame<TeamTurnStartResponses>();
        if (queue == null || Simulator.TakeExecutionContinuation() is not { } execution) return null;
        return new(this, prefix, queue.Responses, execution, string.Empty, progress);
    }
}
