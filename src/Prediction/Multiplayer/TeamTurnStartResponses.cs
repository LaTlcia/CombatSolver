using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

internal enum TeamResumePoint { Card, Potion, Enemy, AutoPostPlay, BeforeHand, HandDraw, AfterPlayerStart, AutoPrePlay, SoloReplay }

internal sealed record TeamPendingResponse(TurnStartChoiceRequest Request, TeamResumePoint Point, int? NextListener);

// A phase owns one shared simulator. Only the unwound program frames of each
// waiting seat are parked. They all participate in the SAME continuation Fork.
internal sealed class TeamTurnStartResponses(ISet<uint> deaths) : ICombatPredictionExecutionFrame
{
    private sealed record Pending(Player Owner, TeamPendingResponse Response, IReadOnlyList<PredictionExecutionStep> Steps,
        PowerModel? Source, int? Amount, (PredictedCard Card, string Key)[]? Panel)
    {
        public Pending Fork(PredictionForkContext context)
            => this with
            {
                Response = Response with { Request = SimulatedCombatState.ForkExecutionChoice(Response.Request, context) },
                Steps = Steps.Select(step => step.Fork(context)).ToArray(),
                Source = Source == null ? null : context.RequireRemap(Source),
                Panel = Panel?.Select(pair => (context.RequireRemap(pair.Card), pair.Key)).ToArray()
            };
    }

    internal ISet<uint> Deaths { get; } = deaths;
    private readonly List<Pending> _waiting = [];
    internal bool IsWaiting(Player player) => _waiting.Any(entry => entry.Owner == player);
    internal TeamPendingResponse[] Responses => _waiting.Select(entry => entry.Response).ToArray();
    private IEnumerable<PredictionExecutionStep> Steps => _waiting.SelectMany(p => p.Steps);
    public IEnumerable<CombatPredictionHistoryEntry> DeferredEntries => Steps.SelectMany(step => step.Frame.DeferredEntries);
    public IEnumerable<CardPlay> ActiveCardPlays => Steps.SelectMany(step => step.Frame.ActiveCardPlays);

    public void PrepareFork(PredictionForkContext context)
    {
        SimulatedCombatState.ForkExecutionDeaths(Deaths, context);
        foreach (var entry in _waiting)
        {
            SimulatedCombatState.PrepareExecutionChoiceFork(entry.Response.Request, context);
            foreach (var step in entry.Steps) step.Frame.PrepareFork(context);
        }
        foreach (var step in Steps) step.Scopes?.PrepareFork(context);
    }

    public ICombatPredictionExecutionFrame Fork(PredictionForkContext context)
    {
        var copy = new TeamTurnStartResponses(context.RequireRemap(Deaths));
        foreach (var entry in _waiting) copy._waiting.Add(entry.Fork(context));
        return copy;
    }

    private static (PredictedCard Card, string Key)[]? Options(CombatPredictionSimulator sim, Player owner, PileType pile)
        => pile == PileType.None ? null : sim.State.GetPlayerCombatState(owner).GetCardPile(pile)?.Cards
            .Select(c => (c, CardChoiceSupport.ChoiceCardKey(c))).ToArray();

    private static bool Reject(SimulatedCombatState combat, TurnStartChoiceRequest request, string reason)
    {
        combat.ClearPendingTurnStartChoice();
        combat.SetPendingTurnStartChoice(request with
        {
            TeamSetupConflict = $"{request.Timing} · 席位 {request.Chooser} · {request.SourceId}/{request.Effect} · {reason}"
        });
        return false;
    }

    internal static bool CanReplaySolo(SimulatedCombatState combat, TurnStartChoiceRequest request)
        => combat.Players.Count == 1 && request.Chooser == combat.Players[0].NetId
            && request.Timing is PlanChoiceTiming.PlayerTurnEnd or PlanChoiceTiming.PlayerTurnStart
            && request.Spec != null && request.Effect != PlanChoiceEffect.ModDefined && request.TeamSetupConflict == null;

    internal bool Park(CombatPredictionSimulator sim, SimulatedCombatState combat, Player owner, TeamResumePoint point)
    {
        if (combat.PendingTurnStartChoice is not { } request) return false;
        // Solo actions omit the seat token. The shared teacher executes them
        // through the same response queue, where every entry needs a chooser.
        if (request.Chooser == null && combat.Players.Count == 1 && combat.Players[0] == owner)
            request = request with { Chooser = owner.NetId };
        if (request.Chooser != owner.NetId || IsWaiting(owner))
            return Reject(combat, request, $"无法绑定到当前执行席位 {owner.NetId}");
        if (request.Spec == null || sim.ParkExecutionSteps() is not { } steps)
        {
            if (!CanReplaySolo(combat, request))
                return Reject(combat, request, $"{point} 未提供完整的执行帧");
            combat.ClearPendingTurnStartChoice();
            combat.SetPendingTurnStartChoice(request);
            return false;
        }
        var panel = Options(sim, owner, request.SourcePile);
        if (panel == null && request.SourcePile != PileType.None)
            return Reject(combat, request, $"无法冻结 {request.SourcePile} 原生选项");
        var source = combat.EffectivePowers().FirstOrDefault(p => p.Owner == owner.Creature && p.Id.Entry == request.SourceId);
        int? next = steps.Select(s => s.Frame.NextListener).LastOrDefault(i => i.HasValue);
        _waiting.Add(new(owner, new(request, point, next), steps, source, source?.Amount, panel));
        combat.ClearPendingTurnStartChoice();
        return true;
    }

    // Once every seat has reached its pause/completion point, present the queue as
    // a single resumable choice. Alternative responders branch from this very seed.
    internal bool Publish(CombatPredictionSimulator sim, SimulatedCombatState combat)
    {
        if (_waiting.Count == 0) return true;
        foreach (var entry in _waiting)
        {
            var request = entry.Response.Request;
            if (entry.Source?.Amount != entry.Amount ||
                entry.Panel != null && (Options(sim, entry.Owner, request.SourcePile) is not { } current ||
                    !entry.Panel.SequenceEqual(current)))
                return Reject(combat, request, "其他席位改变了已打开的原生选项");
            if (_waiting.Count > 1 && request.Spec!.IsImplicitAllSelection)
                return Reject(combat, request, "并发隐式选牌的原生执行次序尚未覆盖");
        }
        var first = _waiting[0].Response.Request;
        combat.SetPendingTurnStartChoice(first with
        {
            TeamSetupCompletedBeforeChoice = true,
            OtherTeamResponders = _waiting.Skip(1).Select(p => p.Owner.NetId).ToArray()
        });
        // The scheduler itself has no card/power scope. Each inner step restores its
        // own saved timing and scopes. Capturing them twice would overlap the scopes.
        var timing = combat.ActiveActionChoiceTiming;
        combat.SetActionChoiceTiming(PlanChoiceTiming.Action);
        try { sim.CaptureExecutionChoice(this); }
        finally { combat.SetActionChoiceTiming(timing); }
        return false;
    }

    public bool Resume(CombatPredictionSimulator simulator)
    {
        var combat = (SimulatedCombatState)simulator.State.CombatState;
        ulong? chooser = combat.ActiveExecutionChoices.NextChooser;
        int index = _waiting.FindIndex(entry => entry.Owner.NetId == chooser);
        if (index < 0) throw new InvalidPlannedChoiceBranchException($"席位 {chooser} 没有待响应的原生选择。");
        var selected = _waiting[index];
        _waiting.RemoveAt(index);
        combat.SetActionChoiceTiming(selected.Response.Request.Timing);
        int historyStart = simulator.History.Entries.Count;
        bool complete = simulator.ResumeExecutionSteps(selected.Steps);
        if (selected.Response.Point == TeamResumePoint.HandDraw)
            TriggeredPowerSupport.CompensateHistorySince(simulator, combat, historyStart);
        if (!complete || combat.HasPendingChoice)
        {
            if (!simulator.HasPendingChoice) return false;
            if (!Park(simulator, combat, selected.Owner, selected.Response.Point)) return false;
        }
        else if (selected.Response.Point != TeamResumePoint.AutoPostPlay &&
            !CombatBeamSolver.ContinueTeamSetup(simulator, combat, selected.Owner, this,
                selected.Response.Point, sideStarted: true)) return false;
        return Publish(simulator, combat);
    }
}
