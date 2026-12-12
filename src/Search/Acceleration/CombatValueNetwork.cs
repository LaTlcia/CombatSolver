using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace CombatSolver;

// Raw FP32 heads are (win logit, predicted loss / 40). Postprocessing belongs
// to the search policy and is never applied by the device or the SIMD kernel.
internal static class CombatValueNetwork
{
    internal const int Inputs = CombatValueFeatures.Width, Hidden = 32, Outputs = 2;
    internal const int MinQueuedRows = 128;
    private const int B1 = Inputs * Hidden, W2 = B1 + Hidden, B2 = W2 + Hidden * Outputs;
    private static readonly float[] parameters = ReadParameters();
    private static readonly float[] transposed = Transpose();
    internal static ReadOnlySpan<float> Parameters => parameters;
    internal delegate bool TryInfer(ReadOnlySpan<float> rows, Span<float> output);
    internal static TryInfer? Host;
    private static long cpuBatches;
    internal static long CpuBatches => Interlocked.Read(ref cpuBatches);

    private static float[] ReadParameters()
    {
        using var stream = typeof(CombatValueNetwork).Assembly.GetManifestResourceStream("CombatSolver.CombatValueNet.bin")
            ?? throw new InvalidDataException("Missing embedded combat value network.");
        if (stream.Length != (B2 + Outputs) * sizeof(float))
            throw new InvalidDataException($"Invalid value network length: {stream.Length}.");
        float[] weights = new float[B2 + Outputs];
        var bytes = MemoryMarshal.AsBytes(weights.AsSpan());
        stream.ReadExactly(bytes);
        for (int i = 0; i < weights.Length; i++)
        {
            if (!BitConverter.IsLittleEndian)
                weights[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * sizeof(float))..]);
            if (!float.IsFinite(weights[i]))
                throw new InvalidDataException($"Non-finite value network weight {i}.");
        }
        return weights;
    }

    // Each SIMD lane owns one hidden neuron. Accumulating in feature order
    // avoids horizontal reductions and preserves the scalar/shader sum order.
    private static float[] Transpose()
    {
        float[] matrix = new float[B1];
        for (int i = 0; i < Inputs; i++)
            for (int h = 0; h < Hidden; h++)
                matrix[i * Hidden + h] = parameters[h * Inputs + i];
        return matrix;
    }

    private static void Validate(ReadOnlySpan<float> rows, Span<float> output)
    {
        if (rows.Length % Inputs != 0 || output.Length != rows.Length / Inputs * Outputs || rows.Overlaps(output))
            throw new ArgumentException("Expected disjoint 64-float input and 2-float output rows.");
    }

    internal static void Evaluate(ReadOnlySpan<float> rows, Span<float> output)
    {
        Validate(rows, output);
        if (rows.IsEmpty) return;
        if (rows.Length >= MinQueuedRows * Inputs && Volatile.Read(ref Host) is { } infer && infer(rows, output)) return;
        Forward(rows, output, Vector.IsHardwareAccelerated);
        Interlocked.Increment(ref cpuBatches);
    }

    internal static void Simd(ReadOnlySpan<float> rows, Span<float> output)
    {
        Validate(rows, output);
        Forward(rows, output, Vector.IsHardwareAccelerated);
    }

    internal static void Scalar(ReadOnlySpan<float> rows, Span<float> output)
    {
        Validate(rows, output);
        Forward(rows, output, false);
    }

    private static void Forward(ReadOnlySpan<float> rows, Span<float> output, bool simd)
    {
        Span<float> hidden = stackalloc float[Hidden];
        for (int row = 0; row < rows.Length / Inputs; row++)
        {
            var input = rows.Slice(row * Inputs, Inputs);
            if (simd) Activate(input, hidden);
            else
            {
                for (int h = 0; h < Hidden; h++)
                {
                    float sum = parameters[B1 + h];
                    for (int i = 0; i < Inputs; i++)
                        sum += parameters[h * Inputs + i] * input[i];
                    hidden[h] = MathF.Max(0, sum);
                }
            }
            float win = parameters[B2], loss = parameters[B2 + 1];
            for (int h = 0; h < Hidden; h++)
            {
                win += parameters[W2 + h] * hidden[h];
                loss += parameters[W2 + Hidden + h] * hidden[h];
            }
            output[2 * row] = win;
            output[2 * row + 1] = loss;
        }
    }

    private static void Activate(ReadOnlySpan<float> input, Span<float> hidden)
    {
        int width = Vector<float>.Count;
        var matrix = MemoryMarshal.Cast<float, Vector<float>>(transposed.AsSpan());
        var neurons = MemoryMarshal.Cast<float, Vector<float>>(hidden);
        // Four concurrent accumulators on NEON and AVX. Wider vectors use
        // two independent chains instead of overreading a 32-neuron row.
        for (int block = 0; block < neurons.Length; block += 4)
        {
            int start = B1 + block * width;
            var a = new Vector<float>(parameters, start);
            var b = new Vector<float>(parameters, start + width);
            var c = width <= 8 ? new Vector<float>(parameters, start + 2 * width) : default;
            var d = width <= 8 ? new Vector<float>(parameters, start + 3 * width) : default;
            for (int i = 0; i < Inputs; i++)
            {
                int k = i * (Hidden / width) + block;
                var x = new Vector<float>(input[i]);
                a += matrix[k] * x;
                b += matrix[k + 1] * x;
                if (width <= 8)
                {
                    c += matrix[k + 2] * x;
                    d += matrix[k + 3] * x;
                }
            }
            neurons[block] = Vector.Max(Vector<float>.Zero, a);
            neurons[block + 1] = Vector.Max(Vector<float>.Zero, b);
            if (width <= 8)
            {
                neurons[block + 2] = Vector.Max(Vector<float>.Zero, c);
                neurons[block + 3] = Vector.Max(Vector<float>.Zero, d);
            }
        }
    }
}
