using System.Buffers.Binary;
using System.Text;

namespace CombatSolver;

// Each pipe is single-writer. Validate the fixed header before allocating either variable section.
// Control is a UTF-8 verb + request ID (+ counters), followed by raw request/route JSON, never base64.
internal readonly record struct WorkerFrame(string Control, byte[] Payload)
{
    internal const int MaxRequestBytes = 32 << 20;
    internal const int MaxVictoryBytes = 16 << 20;
    private const int MaxControlBytes = 256;
    private const uint Magic = 0x31575343; // CSW1, little endian
    private const int HeaderBytes = 10;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static async Task<WorkerFrame> ReadAsync(Stream pipe, bool request, CancellationToken token = default)
    {
        byte[] header = new byte[HeaderBytes];
        await pipe.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4));
        int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(6));
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || count is <= 0 or > MaxControlBytes ||
            size < 0 || size > (request ? MaxRequestBytes : MaxVictoryBytes))
            throw new InvalidDataException("Invalid search worker frame header");
        byte[] text = new byte[count];
        await pipe.ReadExactlyAsync(text, token).ConfigureAwait(false);
        string control = Utf8.GetString(text);
        Validate(control, size, request);
        byte[] payload = size == 0 ? [] : new byte[size];
        if (size != 0) await pipe.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return new WorkerFrame(control, payload);
    }

    internal static async Task WriteAsync(Stream pipe, string control, ReadOnlyMemory<byte> payload = default,
        CancellationToken token = default)
    {
        Validate(control, payload.Length, control.StartsWith("REQUEST ", StringComparison.Ordinal));
        int count = Utf8.GetByteCount(control);
        if (count is <= 0 or > MaxControlBytes) throw new InvalidDataException("Invalid worker control size");
        byte[] prefix = new byte[HeaderBytes + count];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(prefix.AsSpan(4), (ushort)count);
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(6), payload.Length);
        Utf8.GetBytes(control, prefix.AsSpan(HeaderBytes));
        await pipe.WriteAsync(prefix, token).ConfigureAwait(false);
        if (!payload.IsEmpty) await pipe.WriteAsync(payload, token).ConfigureAwait(false);
        await pipe.FlushAsync(token).ConfigureAwait(false);
    }

    private static void Validate(string control, int size, bool request)
    {
        if (request != control.StartsWith("REQUEST ", StringComparison.Ordinal) ||
            (request || control.StartsWith("WIN ", StringComparison.Ordinal)) != (size > 0) ||
            size > (request ? MaxRequestBytes : MaxVictoryBytes))
            throw new InvalidDataException("Unexpected worker frame payload");
    }
}
