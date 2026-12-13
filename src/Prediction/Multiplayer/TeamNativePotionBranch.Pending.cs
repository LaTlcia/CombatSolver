using MegaCrit.Sts2.Core.Entities.Cards;

namespace CombatSolver;

internal sealed partial class TeamNativePotionBranch
{
    internal string PlayDigest() => TeamDecisionRoot.Digest(new
    {
        RoundNumber, _extraPlayers, Ready = _ready.Order(),
        Players = Combat.Players.Select(p => new
        {
            p.NetId, Simulator.State.GetPlayerCombatState(p).Phase,
            Text = ContinuationStamp.CapturePredicted(p, Simulator, Combat.GetPlayerTurnNumber(p)).StateText
        })
    });

    // Match the complete ordered native panel before answering even a single
    // token. In particular, two physical copies must not collapse into one.
    private static bool MatchesPanel(TeamPendingReceipt pending, TurnStartChoiceRequest request)
    {
        if (request.Spec is not { } spec || request.Chooser != pending.Actor ||
            request.TeamSetupConflict != null || pending.Options.Length != spec.Options.Count ||
            pending.Min != Math.Min(spec.MinCount, spec.Options.Count) ||
            pending.Max != Math.Min(spec.MaxCount, spec.Options.Count) ||
            pending.Source.Length != 0 && request.SourceId.Length != 0 && request.SourceId != pending.Source)
            return false;
        for (int i = 0; i < pending.Options.Length; ++i)
            if (pending.Options[i] != CardChoiceSupport.ChoiceCardKey(spec.Options[i])) return false;
        return true;
    }

    internal IEnumerable<(TeamAction Action, TeamNativePotionBranch Branch)> PendingSuccessors(
        TeamPendingReceipt pending, CancellationToken token, TeamAction? directed = null, PendingObserver? observe = null)
    {
        using var isolation = SimulationNotificationIsolation.Enter();
        if (directed != null && (directed.Kind != "Choice" || directed.ActorId != pending.Actor ||
            directed.ItemId != pending.Prompt || directed.TargetId != null || directed.Slot != null ||
            directed.Choices is not { Length: > 0 })) yield break;
        token.ThrowIfCancellationRequested();
        var answer = new TeamAction(pending.Actor, "Choice", pending.Prompt, null);
        if (pending.Trigger is { } trigger)
        {
            var actor = Combat.Players.SingleOrDefault(p => p.NetId == trigger.ActorId);
            if (actor == null || !CanAct(actor) || trigger.Slot == null || trigger.Kind is not ("Card" or "Potion"))
                yield break;
            var target = Combat.Players.Select(p => p.Creature).Concat(Combat.Enemies)
                .SingleOrDefault(c => c.CombatId == trigger.TargetId);
            if (trigger.TargetId.HasValue && target == null) yield break;
            var expected = directed == null ? null : trigger with { Choices = directed.Choices };
            foreach (var (played, child) in ApplyWithChoices(actor, target, trigger, expected, token, null, receipt: pending))
                if (played.Choices is { Length: > 0 } && child.LastPotionChoices.Count > 0)
                    yield return (answer with { Choices = played.Choices }, child);
            yield break;
        }

        // Resume only the parked execution frame. No listener or RNG prefix
        // runs a second time when trying the next physical selection.
        var seed = Fork();
        var starting = seed.Combat.Players.Where(p => seed.CanAct(p)).ToArray();
        if (starting.Length == 0) yield break;
        bool capture = seed.Simulator.BeginExecutionContinuationCapture();
        seed.Combat.BeginActionChoices([]);
        try
        {
            seed.Combat.SetActionChoiceTiming(PlanChoiceTiming.PlayerTurnStart);
            if (CombatBeamSolver.StartTeamPlayerTurn(seed.Simulator, seed.Combat, starting,
                seed._extraPlayers.Length != 0, seed._deaths, sidePrepared: true)) yield break;
        }
        finally
        {
            seed.Combat.EndActionChoices();
            if (capture) seed.Simulator.EndExecutionContinuationCapture();
        }
        var progress = new TeamRoundTransition.Progress([], RoundNumber, 0, 0, starting[0], seed._extraPlayers);
        var pause = seed.CaptureRoundPause(progress, 0);
        if (pause == null || !pending.Waiting.SequenceEqual(pause.Responses.Select(r => r.Request.Chooser!.Value)) ||
            !MatchesPanel(pending, pause.Responses[0].Request)) yield break;
        foreach (var (tokens, state) in seed.RoundSuccessors(token, directed?.Choices, null,
            opening: pause, firstSeat: pending.Actor, observe: observe))
            if (tokens is { Length: > 0 }) yield return (answer with { Choices = tokens }, state);
    }
}
