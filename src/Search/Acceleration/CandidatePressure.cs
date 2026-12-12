using System.Buffers;
using System.Numerics;

namespace CombatSolver;

// Four float32 planes: weakest living HP, available block, gross ordinary threat,
// effective enemy HP removed by the candidate. Integer inputs keep all eight
// dyadic scenarios exactly representable on NEON, AVX and shader hardware.
internal sealed class PressureBatch(int capacity, bool owned = false) : IDisposable
{
    internal const int Planes = 4;
    internal readonly float[] Features = owned ? new float[checked(Planes * capacity)] : ArrayPool<float>.Shared.Rent(checked(Planes * capacity));
    internal readonly float[] Scores = owned ? new float[capacity] : ArrayPool<float>.Shared.Rent(capacity);
    internal int Stride { get; } = capacity;
    internal int Count { get; private set; }

    [ThreadStatic] private static PressureBatch? scratch;

    internal static PressureBatch Rent(int count)
    {
        if (count >= 512) return new(count);
        var result = scratch ?? new PressureBatch(512);
        scratch = null;
        result.Count = 0;
        return result;
    }

    internal PressureBatch Detach()
    {
        var copy = new PressureBatch(Count, owned: true) { Count = Count };
        for (int plane = 0; plane < Planes; plane++)
            Features.AsSpan(plane * Stride, Count).CopyTo(copy.Features.AsSpan(plane * Count));
        return copy;
    }

    internal void Add(int hp, int block, int threat, int progress)
    {
        int i = Count++;
        Features[i] = Math.Clamp(hp, 0, 2048);
        Features[Stride + i] = Math.Clamp(block, 0, 2048);
        Features[2 * Stride + i] = Math.Clamp(threat, 0, 2048);
        Features[3 * Stride + i] = Math.Clamp(progress, -2048, 2048);
    }

    public void Dispose()
    {
        if (owned) return;
        if (Stride == 512 && scratch == null)
        {
            scratch = this;
            return;
        }
        ArrayPool<float>.Shared.Return(Features);
        ArrayPool<float>.Shared.Return(Scores);
    }
}

internal static class CandidatePressure
{
    // Installed only by the game host. Standalone search workers never touch Godot.
    internal static Action<PressureBatch>? Host;
    internal static void Evaluate(PressureBatch batch)
    {
        if (batch.Count < 16)
        {
            for (int i = 0; i < batch.Count; i++) batch.Scores[i] = Scalar(batch, i);
        }
        else if (Volatile.Read(ref Host) is { } score) score(batch);
        else Simd(batch);
    }

    internal static float Scalar(PressureBatch b, int i)
    {
        float hp = b.Features[i], block = b.Features[b.Stride + i], threat = b.Features[2 * b.Stride + i];
        return Scalar(hp, block, threat, b.Features[3 * b.Stride + i]);
    }

    internal static float Scalar(float hp, float block, float threat, float progress)
    {
        float sum = 0;
        for (int k = 1; k <= 8; k++)
        {
            float loss = Math.Max(0f, threat * (k * .25f) - block);
            sum += Math.Clamp(hp - loss, -32f, 32f);
        }
        return (sum + Math.Clamp(progress, -64f, 64f)) / 1024f;
    }

    internal static void Simd(PressureBatch b)
    {
        int i = 0, width = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated)
        {
            Vector<float> cap = new(32), progressCap = new(64);
            for (; i <= b.Count - width; i += width)
            {
                var hp = new Vector<float>(b.Features, i);
                var block = new Vector<float>(b.Features, b.Stride + i);
                var threat = new Vector<float>(b.Features, 2 * b.Stride + i);
                var sum = Vector<float>.Zero;
                for (int k = 1; k <= 8; k++)
                {
                    var loss = Vector.Max(Vector<float>.Zero, threat * (k * .25f) - block);
                    sum += Vector.Min(cap, Vector.Max(-cap, hp - loss));
                }
                var progress = new Vector<float>(b.Features, 3 * b.Stride + i);
                ((sum + Vector.Min(progressCap, Vector.Max(-progressCap, progress))) * (1f / 1024f)).CopyTo(b.Scores, i);
            }
        }
        for (; i < b.Count; i++) b.Scores[i] = Scalar(b, i);
    }
}
