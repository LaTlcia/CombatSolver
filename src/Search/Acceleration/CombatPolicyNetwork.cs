using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace CombatSolver;

// The file contains W1[32,64], b1[32], W2[32], b2[1] as little-endian FP32.
// The two projections meet before ReLU. A parent's preactivation vector is
// read-only for every candidate, including revealed choices from the same play.
internal static class CombatPolicyNetwork
{
    internal const int StateWidth = CombatPolicyFeatures.StateWidth, ActionWidth = CombatPolicyFeatures.ActionWidth;
    internal const int Hidden = 32, Inputs = StateWidth + ActionWidth;
    private const int B1 = Inputs * Hidden, W2 = B1 + Hidden, B2 = W2 + Hidden;
    private static readonly float[] weights = Load();
    private static readonly float[] columns = Transpose();
    internal static ReadOnlySpan<float> Parameters => weights;

    private static float[] Load()
    {
        using var stream = typeof(CombatPolicyNetwork).Assembly.GetManifestResourceStream("CombatSolver.CombatPolicyNet.bin")
            ?? throw new InvalidDataException("Missing embedded combat policy network.");
        if (stream.Length != (B2 + 1) * sizeof(float))
            throw new InvalidDataException($"Invalid policy network length {stream.Length}.");
        float[] values = new float[B2 + 1];
        var bytes = MemoryMarshal.AsBytes(values.AsSpan());
        stream.ReadExactly(bytes);
        for (int i = 0; i < values.Length; i++)
        {
            if (!BitConverter.IsLittleEndian)
                values[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * sizeof(float))..]);
            if (!float.IsFinite(values[i])) throw new InvalidDataException($"Non-finite policy weight {i}.");
        }
        return values;
    }

    private static float[] Transpose()
    {
        float[] result = new float[B1];
        for (int i = 0; i < Inputs; i++)
            for (int h = 0; h < Hidden; h++)
                result[i * Hidden + h] = weights[h * Inputs + i];
        return result;
    }

    internal static void Prepare(ReadOnlySpan<float> state, Span<float> hidden)
    {
        if (state.Length != StateWidth || hidden.Length != Hidden || state.Overlaps(hidden))
            throw new ArgumentException("Expected disjoint 40-float state and 32-float preactivation.");
        Project(state, 0, weights.AsSpan(B1, Hidden), hidden);
    }

    internal static float Score(ReadOnlySpan<float> hidden, ReadOnlySpan<float> action)
    {
        if (hidden.Length != Hidden || action.Length != ActionWidth)
            throw new ArgumentException("Expected 32-float preactivation and 24-float action.");
        Span<float> result = stackalloc float[Hidden];
        Project(action, StateWidth, hidden, result);
        float value = weights[B2];
        for (int h = 0; h < Hidden; h++)
            value += MathF.Max(0, result[h]) * weights[W2 + h];
        if (!float.IsFinite(value)) throw new InvalidOperationException("Non-finite policy score.");
        return value;
    }

    // Keep the scalar summation order across NEON and AVX. Each SIMD element
    // accumulates a distinct neuron; no horizontal reduction in either tower.
    private static void Project(ReadOnlySpan<float> x, int offset, ReadOnlySpan<float> seed, Span<float> result)
    {
        var matrix = MemoryMarshal.Cast<float, Vector<float>>(columns.AsSpan(offset * Hidden));
        var bias = MemoryMarshal.Cast<float, Vector<float>>(seed);
        var output = MemoryMarshal.Cast<float, Vector<float>>(result);
        int stride = Hidden / Vector<float>.Count;
        for (int h = 0; h < stride; h += 4)
        {
            var a = bias[h];
            var b = bias[h + 1];
            var c = stride >= 4 ? bias[h + 2] : default;
            var d = stride >= 4 ? bias[h + 3] : default;
            for (int i = 0; i < x.Length; i++)
            {
                var factor = new Vector<float>(x[i]);
                int row = i * stride + h;
                a += matrix[row] * factor;
                b += matrix[row + 1] * factor;
                if (stride < 4) continue;
                c += matrix[row + 2] * factor;
                d += matrix[row + 3] * factor;
            }
            output[h] = a;
            output[h + 1] = b;
            if (stride < 4) continue;
            output[h + 2] = c;
            output[h + 3] = d;
        }
    }
}
