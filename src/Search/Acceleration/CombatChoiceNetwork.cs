using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace CombatSolver;

// Little-endian FP32 W1[16,32], b1[16], W2[16], b2. Project several
// independent hidden neurons per vector, preserving the input summation order.
internal static class CombatChoiceNetwork
{
    internal const int Inputs = CombatChoiceFeatures.Width, Hidden = 16;
    private const int B1 = Inputs * Hidden, W2 = B1 + Hidden, B2 = W2 + Hidden;
    private static readonly float[] weights = Load();
    private static readonly float[] columns = Transpose();
    internal static ReadOnlySpan<float> Parameters => weights;

    private static float[] Load()
    {
        using var stream = typeof(CombatChoiceNetwork).Assembly.GetManifestResourceStream("CombatSolver.CombatChoiceNet.bin")
            ?? throw new InvalidDataException("Missing embedded combat choice network.");
        if (stream.Length != (B2 + 1) * sizeof(float))
            throw new InvalidDataException($"Invalid choice network length {stream.Length}.");
        float[] values = new float[B2 + 1];
        var bytes = MemoryMarshal.AsBytes(values.AsSpan());
        stream.ReadExactly(bytes);
        for (int i = 0; i < values.Length; i++)
        {
            if (!BitConverter.IsLittleEndian)
                values[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * sizeof(float))..]);
            if (!float.IsFinite(values[i])) throw new InvalidDataException($"Non-finite choice weight {i}.");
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

    internal static float Score(ReadOnlySpan<float> features)
    {
        if (features.Length != Inputs) throw new ArgumentException("Expected one 32-float choice row.");
        var matrix = MemoryMarshal.Cast<float, Vector<float>>(columns.AsSpan());
        var bias = MemoryMarshal.Cast<float, Vector<float>>(weights.AsSpan(B1, Hidden));
        int stride = Hidden / Vector<float>.Count;
        Span<float> hidden = stackalloc float[Hidden];
        if (stride == 1)
        {
            var a = bias[0];
            for (int i = 0; i < Inputs; i++) a += matrix[i] * new Vector<float>(features[i]);
            a.CopyTo(hidden);
        }
        else
        {
            var a = bias[0];
            var b = bias[1];
            var c = stride == 4 ? bias[2] : default;
            var d = stride == 4 ? bias[3] : default;
            for (int i = 0; i < Inputs; i++)
            {
                var value = new Vector<float>(features[i]);
                int start = i * stride;
                a += matrix[start] * value;
                b += matrix[start + 1] * value;
                if (stride != 4) continue;
                c += matrix[start + 2] * value;
                d += matrix[start + 3] * value;
            }
            var result = MemoryMarshal.Cast<float, Vector<float>>(hidden);
            result[0] = a;
            result[1] = b;
            if (stride == 4) { result[2] = c; result[3] = d; }
        }
        float score = weights[B2];
        for (int h = 0; h < Hidden; h++) score += MathF.Max(0, hidden[h]) * weights[W2 + h];
        if (!float.IsFinite(score)) throw new InvalidOperationException("Non-finite choice score.");
        return score;
    }

    internal static void ScoreBatch(ReadOnlySpan<float> rows, Span<float> scores)
    {
        if (rows.Length != checked(scores.Length * Inputs) || rows.Overlaps(scores))
            throw new ArgumentException("Expected disjoint 32-float choice rows and one score per row.");
        for (int i = 0; i < scores.Length; i++) scores[i] = Score(rows.Slice(i * Inputs, Inputs));
    }
}
