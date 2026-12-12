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
internal sealed record TeamAdviceEnvelope(int Version, string BattleId, string Root, long Sequence,
    ulong Recipient, TeamAdviceAction[] Actions, string Condition, TeamAdvicePlayerCost[] Costs, bool Won = false, bool Terminal = false);
internal sealed record ReceivedTeamAdvice(ulong Sender, TeamAdviceEnvelope Advice);

internal static class TeamAdviceProtocol
{
    internal const int Version = 4;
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
            if (advice.Version != Version) return null;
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

    private static bool Valid(TeamAdviceEnvelope advice, ulong[] members)
        => advice.Version == Version && advice.Sequence > 0 && members.Contains(advice.Recipient)
           && Text(advice.BattleId, 256) && Text(advice.Root, 256) && Text(advice.Condition, 512, true)
           && advice.Actions is { Length: <= 2048 } && advice.Actions.All(action => action != null
               && members.Contains(action.Actor) && action.Kind is ("PlayCard" or "UsePotion" or "EndTurn" or "Choice")
               && Text(action.Item, 128, true) && Text(action.Target, 128, true)
               && (action.Slot == null || action.Slot is >= 0 and < 128)
               && (action.Choices == null || (action.Choices.Length <= 64 && action.Choices.All(c => Text(c, 512)))))
           && advice.Costs is { Length: >= 2 and <= 4 } && advice.Costs.Length == members.Length
           && advice.Costs.All(cost => cost != null && cost.DirectKillHpLost >= 0 && cost.HpLoss >= cost.DirectKillHpLost && cost.HpAfter >= 0 && members.Contains(cost.Player)
               && cost.Potions is { Length: <= 256 } && cost.Potions.All(potion => Text(potion, 128)))
           && advice.Costs.Select(cost => cost.Player).Distinct().Count() == members.Length;
}
