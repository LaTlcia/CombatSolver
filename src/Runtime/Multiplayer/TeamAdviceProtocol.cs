using System.IO.Compression;
using System.Buffers.Binary;
using System.Text.Json;

namespace CombatSolver;

internal sealed record TeamAdviceAction(ulong Actor, string Kind, string Item, string Target,
    int? Slot = null, string[]? Choices = null);
internal sealed record TeamAdvicePlayerCost(ulong Player, int HpLoss, string[] Potions, int HpAfter = 0, int DirectKillHpLost = 0)
{
    internal static TeamAdvicePlayerCost FromOutcome(TeamMemberOutcome member) =>
        new(member.PlayerId, member.HpLost, member.PotionsUsed, member.HpAfter, member.DirectKillHpLost);
}
internal sealed record TeamChoiceReceipt(ulong Actor, uint ChoiceId, string Before, string After);
internal sealed record TeamAdviceEnvelope(int Version, string BattleId, string Root, long Sequence,
    ulong Recipient, TeamAdviceAction[] Actions, string Condition, TeamAdvicePlayerCost[] Costs, bool Won = false, bool Terminal = false,
    TeamChoiceReceipt? Receipt = null);
internal sealed record ReceivedTeamAdvice(ulong Sender, TeamAdviceEnvelope Advice);

internal static class TeamAdviceProtocol
{
    internal const int Version = 4;
    internal const int PendingVersion = 5;
    internal static bool Accepts(TeamDecisionRoot root, TeamAdviceEnvelope envelope) =>
        envelope.Root == root.Fingerprint && envelope.BattleId == root.BattleId &&
        (root.Pending is { } prompt
            ? envelope.Receipt is { } receipt && receipt.Actor == prompt.Actor && receipt.ChoiceId == prompt.ChoiceId &&
                receipt.Before == prompt.Before && envelope.Version == PendingVersion && envelope.Actions is [{ Kind: "Choice" } first, ..] &&
                first.Item == prompt.Prompt && first.Actor == prompt.Actor && envelope.Actions.Skip(1).All(a => a.Kind != "Choice")
            : envelope.Receipt == null && envelope.Version == Version && envelope.Actions.All(a => a.Kind != "Choice"));
    internal const int MaxBytes = 60 * 1024;
    private const int MaxDecodedBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 10 };
    private sealed record Packet(string FromInstance, string ToInstance, TeamAdviceEnvelope Advice);

    internal static byte[]? Encode(TeamAdviceEnvelope advice, string from, string to, ulong[] members)
        => Encode(advice, from, to, members, out _);

    internal static byte[]? Encode(TeamAdviceEnvelope advice, string from, string to, ulong[] members, out string reason)
    {
        reason = "action-limit";
        if (advice.Actions is { Length: > 2048 }) return null;
        reason = "invalid-envelope";
        if (!Valid(advice, members)) return null;
        reason = "decoded-size-limit";
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Packet(from, to, advice), Json);
        if (bytes.Length > MaxDecodedBytes) return null;
        var frame = new byte[Math.Min(MaxBytes, 4 + BrotliEncoder.GetMaxCompressedLength(bytes.Length))];
        BinaryPrimitives.WriteInt32LittleEndian(frame, bytes.Length);
        reason = "compressed-size-limit";
        if (!BrotliEncoder.TryCompress(bytes, frame.AsSpan(4), out int count, quality: 3, window: 18)) return null;
        reason = "";
        return frame[..(4 + count)];
    }

    internal static TeamAdviceEnvelope? Decode(ReadOnlySpan<byte> bytes, string from, string to,
        ulong self, ulong[] members, string battle, string root)
        => Decode(bytes, from, to, self, members, battle, root, out _);

    internal static TeamAdviceEnvelope? Decode(ReadOnlySpan<byte> bytes, string from, string to,
        ulong self, ulong[] members, string battle, string root, out string reason)
    {
        reason = "invalid-frame-length";
        if (bytes.Length is <= 4 or > MaxBytes) return null;
        int size = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (size is < 1 or > MaxDecodedBytes) return null;
        var decoded = new byte[size];
        reason = "decompression-failed";
        if (!BrotliDecoder.TryDecompress(bytes[4..], decoded, out int written) || written != size) return null;
        try
        {
            reason = "invalid-json";
            var packet = JsonSerializer.Deserialize<Packet>(decoded, Json);
            reason = "instance-changed";
            if (packet?.FromInstance != from || packet.ToInstance != to) return null;
            reason = "invalid-recipient";
            if (packet.Advice is not { } advice || advice.Recipient != self) return null;
            reason = "version-mismatch";
            if (advice.Version is not (Version or PendingVersion)) return null;
            reason = "battle-changed";
            if (advice.BattleId != battle) return null;
            reason = "root-changed";
            if (advice.Root != root) return null;
            reason = "invalid-envelope";
            if (!Valid(advice, members)) return null;
            reason = "";
            return advice;
        }
        catch (JsonException) { return null; }
    }

    private static bool Text(string? value, int max, bool empty = false)
        => value != null && (empty || value.Length > 0) && value.Length <= max
           && !value.Any(ch => char.IsControl(ch));

    private static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static bool Valid(TeamAdviceEnvelope advice, ulong[] members)
        => advice.Version is Version or PendingVersion && advice.Sequence > 0 && members.Contains(advice.Recipient)
           && Text(advice.BattleId, 256) && Text(advice.Root, 256) && Text(advice.Condition, 512, true)
           && advice.Actions is { Length: <= 2048 } && advice.Actions.All(action => action != null
               && members.Contains(action.Actor) && action.Kind is ("PlayCard" or "UsePotion" or "EndTurn" or "Choice")
               && Text(action.Item, 128, true) && Text(action.Target, 128, true)
               && (action.Slot == null || action.Slot is >= 0 and < 128)
               && (action.Choices == null || (action.Choices.Length <= 64 && action.Choices.All(c => Text(c, 512)))))
           && (advice.Version == Version
                ? advice.Receipt == null && advice.Actions.All(a => a.Kind != "Choice")
                : advice.Receipt is { } r && Digest(r.Before) && Digest(r.After) && Digest(advice.Root) &&
                    advice.Actions is [{ Kind: "Choice", Target.Length: 0, Slot: null, Choices.Length: > 0 } head, ..] &&
                    head.Item == advice.Root && r.Actor == head.Actor && advice.Actions.Skip(1).All(a => a.Kind != "Choice"))
           && advice.Costs is { Length: >= 2 and <= 4 } && advice.Costs.Length == members.Length
           && advice.Costs.All(cost => cost != null && cost.DirectKillHpLost >= 0 && cost.HpLoss >= cost.DirectKillHpLost && cost.HpAfter >= 0 && members.Contains(cost.Player)
               && cost.Potions is { Length: <= 256 } && cost.Potions.All(potion => Text(potion, 128)))
           && advice.Costs.Select(cost => cost.Player).Distinct().Count() == members.Length;
}
