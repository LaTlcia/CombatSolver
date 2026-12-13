using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace CombatSolver;

// Game-thread owner of one interrupted native transaction. A search gets only
// the frozen pre-command root and value receipts, never the suspended Task.
internal static class TeamPendingDecision
{
    private static CombatState? _combat;
    private static TeamDecisionRoot? _before, _current;
    private static TeamAction? _action;
    private static int _round, _turn;
    private static readonly List<NativeChoiceRequest> Requests = [];
    private static NativeChoiceRequest? _visible;

    internal static void Retire(CombatState state)
    {
        if (ReferenceEquals(state, _combat)) Clear();
    }

    internal static void Clear()
    {
        _combat = null;
        _before = _current = null;
        _action = null;
        Requests.Clear();
        _visible = null;
    }

    internal static void Start(CombatState state)
    {
        if (state.Players.Count is < 2 or > 4) return;
        int turn = state.Players.Sum(p => p.PlayerCombatState!.TurnNumber);
        if (ReferenceEquals(state, _combat) && _round == state.RoundNumber && _turn == turn && _action == null)
            return;
        Clear();
        Capture(state, null, turn);
    }

    internal static void Before(CombatState state, TeamAction input)
    {
        Clear();
        if (input.Kind is "Card" or "Potion") Capture(state, input, 0);
    }

    private static void Capture(CombatState state, TeamAction? input, int turn)
    {
        try
        {
            var before = TeamDecisionRoot.Capture(state, allowSetup: input == null);
            if (before.Boundary != null) return;
            _before = before;
            _combat = state;
            _action = input;
            _turn = turn;
            _round = state.RoundNumber;
        }
        catch (Exception error) when (error is NotSupportedException or InvalidOperationException or InvalidDataException)
        {
            TeamShareLog.Write($"stage=pending-root-unsupported reason={error.Message}", true);
        }
    }

    internal static bool Observes(Player player) => _before != null && _combat != null &&
        ReferenceEquals(player.Creature.CombatState, _combat);

    internal static void Observe(NativeChoiceRequest request)
    {
        if (!Observes(request.Player) || !request.RequiresSurface) return;
        _current = null;
        Requests.Add(request);
    }

    internal static uint? ReservedChoiceId(CombatState state, Player player)
    {
        var ids = RunManager.Instance.PlayerChoiceSynchronizer.ChoiceIds;
        for (int i = 0; i < state.Players.Count && i < ids.Count; ++i)
            if (ReferenceEquals(state.Players[i], player) && ids[i] > 0) return ids[i] - 1;
        return null;
    }

    internal static IReadOnlyList<NativeChoiceRequest> OpenRequests(CombatState state) =>
        ReferenceEquals(state, _combat) ? Requests.ToArray() : [];

    internal static NativeChoiceRequest? Visible(CombatState state) => Current(state) == null ? null : _visible;
    internal static bool IsCurrent(CombatState state) => Current(state) != null;

    internal static TeamDecisionRoot? Current(CombatState state)
    {
        if (!ReferenceEquals(state, _combat) || _before == null || state.CurrentSide != CombatSide.Player ||
            _round != state.RoundNumber || Requests.Count == 0) return null;
        // A consumed or interleaved answer changes the native cursor. Never
        // reconstruct an unknown earlier response from the next visible prompt.
        if (Requests.Any(r => r.Completion is not { IsCompleted: false })) return null;
        var request = Requests[0];
        if (request.ObservedOptions == null || ReservedChoiceId(state, request.Player) is not { } id) return null;
        if (_current != null) return _current.Pending!.ChoiceId == id ? _current : null;
        var surface = TeamDecisionRoot.PendingState(state);
        var options = request.ObservedOptions.Select(o => o.StateKey).ToArray();
        var seats = Requests.Select(r => r.Player.NetId).ToArray();
        var prompt = TeamDecisionRoot.Digest(new
        {
            _before.Fingerprint, surface, _action, id,
            Queue = Requests.Select(r => new { r.Player.NetId, Id = ReservedChoiceId(state, r.Player), r.Surface,
                r.SourceId, r.MinSelect, r.MaxSelect, r.CanSkip, r.RequireManualConfirmation, r.ObservedOptions })
        });
        _visible = request;
        var pending = new TeamPendingReceipt(request.Player.NetId, id, prompt, _before.Fingerprint, options,
            request.RequiredCount, request.MaxSelect, request.SourceId, _action, surface, seats);
        return _current = _before.Bind(pending);
    }

    internal static TeamAction? Consume(CombatState state, Player chooser, uint id)
    {
        if (!ReferenceEquals(state, _combat) || _current?.Pending is not { } receipt) return null;
        Clear();
        return receipt.Actor == chooser.NetId && receipt.ChoiceId == id
            ? new(receipt.Actor, "Choice", receipt.Prompt, null) : null;
    }

    internal static bool Verify(CombatState state, TeamDecisionRoot expected) =>
        Current(state) is { Pending: { } p } live && live.Fingerprint == expected.Fingerprint &&
        p.Surface == TeamDecisionRoot.PendingState(state) && _visible is { IsPending: true } prompt &&
        p.Options.SequenceEqual(prompt.Options.Select(CardChoiceSupport.ChoiceCardKey));
}
