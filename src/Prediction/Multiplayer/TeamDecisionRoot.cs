using System.Security.Cryptography;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
namespace CombatSolver;

internal sealed record TeamPendingReceipt(ulong Actor, uint ChoiceId, string Prompt, string Before, string[] Options,
    int Min, int Max, string Source, TeamAction? Trigger, string Surface, ulong[] Waiting);
internal sealed record TeamSeat(ulong Id, uint CreatureId, int Hp, bool Ready);
internal sealed record TeamDecisionRoot(string BattleId, string Fingerprint, TeamSeat[] Seats, string? Boundary)
{
    internal TeamPendingReceipt? Pending { get; init; }
    internal bool UsesNativePotions => Boundary == null;
    internal TeamNativePotionBranch? NativeRoot { get; private init; }

    internal bool ReviewedEndgame { get; private init; }
    internal TeamFixedEndgame? FixedEndgame { get; private init; }

    private IReadOnlyDictionary<CardModel, uint?>? CardIds { get; init; }
    internal uint? PhysicalId(CardModel original) => CardIds?.TryGetValue(original, out uint? id) == true ? id : null;
    internal bool IncludesCard(CardModel original) => CardIds?.ContainsKey(original) == true;

    private static Dictionary<CardModel, uint?> CaptureCardIds(CombatState state)
    {
        var ids = new Dictionary<CardModel, uint?>(ReferenceEqualityComparer.Instance);
        foreach (var p in state.Players)
            foreach (var card in p.PlayerCombatState!.AllCards)
                ids.TryAdd(card, NetCombatCardDb.Instance.TryGetCardId(card, out uint id) ? id : null);
        return ids;
    }

    internal static TeamDecisionRoot Capture(CombatState state, bool captureBranch = true, bool allowSetup = false)
    {
        ulong[] extraPlayers = CombatManager.Instance.PlayersTakingExtraTurn.Select(p => p.NetId).Order().ToArray();
        string? boundary = state.Players.Count is < 2 or > 4 || state.CurrentSide != CombatSide.Player
            ? "需要 2–4 人的玩家出牌阶段" : null;
        var seats = state.Players.Select(player =>
        {
            bool ready = !player.Creature.IsAlive || CombatManager.Instance.IsPlayerReadyToEndTurn(player)
                || extraPlayers.Length > 0 && !extraPlayers.Contains(player.NetId);
            if (!ready && !allowSetup && player.PlayerCombatState?.Phase != PlayerTurnPhase.Play)
                boundary = "成员尚未进入共同出牌阶段";
            return new TeamSeat(player.NetId, player.Creature.CombatId ?? uint.MaxValue,
                player.Creature.CurrentHp, ready);
        }).ToArray();
        string battle = Digest(new { state.RunState.Rng.StringSeed, state.RunState.TotalFloor,
            Encounter = state.Encounter?.Id.Entry, Roster = seats.Select(s => s.Id) });
        string fingerprint = Digest(new { battle, state.RoundNumber, state.CurrentSide, seats, boundary, extraPlayers,
            Native = boundary == null ? NativeFingerprint(state) : null,
            Private = boundary == null ? ContinuationStamp.TeamSimulationState(state) : null });
        var decision = new TeamDecisionRoot(battle, fingerprint, seats, boundary);
        return captureBranch ? decision.Freeze(state, allowSetup) : decision;
    }

    private Dictionary<ulong, (CardModel[] Hand, PotionModel?[] Belt)>? Holdings { get; init; }
    private Dictionary<uint, Creature>? Roster { get; init; }

    internal bool MatchesInput(TeamAction action, CardModel? card, PotionModel? potion, Creature? target)
    {
        if (Holdings == null || !Holdings.TryGetValue(action.ActorId, out var slots)) return false;
        if (action.TargetId is uint id && (target == null || !ReferenceEquals(Roster?.GetValueOrDefault(id), target))) return false;
        return action.Kind switch
        {
            "End" => true,
            "Card" => card != null && action.Slot is int hand && ReferenceEquals(slots.Hand.ElementAtOrDefault(hand), card),
            "Potion" => potion != null && action.Slot is int belt && ReferenceEquals(slots.Belt.ElementAtOrDefault(belt), potion),
            _ => false
        };
    }

    // Materialize once on the game thread, from the same stable journal generation.
    internal TeamDecisionRoot Freeze(CombatState state, bool setup = false)
    {
        if (Boundary != null || NativeRoot != null) return this;
        var branch = TeamNativePotionBranch.Capture(state);
        bool reviewed = !setup && branch.CanExhaust && TeamFixedEndgame.IsReviewedRoot(state, Seats);
        return this with
        {
            NativeRoot = branch, ReviewedEndgame = reviewed,
            FixedEndgame = reviewed ? TeamFixedEndgame.Capture(state) : null,
            CardIds = CaptureCardIds(state),
            Holdings = state.Players.ToDictionary(p => p.NetId,
                p => (p.PlayerCombatState!.Hand.Cards.ToArray(), p.PotionSlots.ToArray())),
            Roster = state.Creatures.Where(c => c.CombatId.HasValue).ToDictionary(c => c.CombatId!.Value)
        };
    }

    internal TeamDecisionRoot Bind(TeamPendingReceipt prompt) =>
        NativeRoot == null || prompt.Before != Fingerprint || Pending != null
            ? throw new InvalidDataException("Pending receipt does not own this frozen team root.")
            : this with { Pending = prompt, Fingerprint = prompt.Prompt, ReviewedEndgame = false, FixedEndgame = null };

    internal TeamDecisionRoot AfterPrompt(TeamNativePotionBranch branch) =>
        this with { Pending = null, NativeRoot = branch, ReviewedEndgame = false, FixedEndgame = null };

    internal TeamDecisionRoot ForkForVerification()
    {
        using var isolation = SimulationNotificationIsolation.Enter();
        return this with { NativeRoot = NativeRoot?.ForkForProof() };
    }

    private static string NativeFingerprint(CombatState state)
    {
        var snapshot = NetFullCombatState.FromRun(state.RunState, justFinishedAction: null);
        snapshot.nextChoiceIds.Clear();
        snapshot.nextRewardIds.Clear();
        var writer = new PacketWriter { WarnOnGrow = false };
        snapshot.Serialize(writer);
        foreach (var player in state.Players)
            NetFullCombatState.CombatPileState.From(player.Deck).Serialize(writer);
        writer.ZeroByteRemainder();
        return Convert.ToHexString(SHA256.HashData(writer.Buffer.AsSpan(0, writer.BytePosition)));
    }

    internal static string PendingState(CombatState state) => Digest(new { Native = NativeFingerprint(state),
        Private = ContinuationStamp.TeamSimulationState(state), state.RoundNumber, state.CurrentSide,
        Seats = state.Players.Select(p => new { p.NetId, p.PlayerCombatState!.Phase, Ready = CombatManager.Instance.IsPlayerReadyToEndTurn(p) }) });
    internal static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
