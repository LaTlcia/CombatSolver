using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CombatSolver;

// Raw FP32 heads are (win logit, predicted loss / 40). Postprocessing belongs
// to the search policy and is never applied by the device or the SIMD kernel.
internal static class CombatValueNetwork
{
    internal const int Inputs = CombatValueFeatures.Width, Hidden = 96, Hidden2 = 48, Outputs = 2;
    internal const int MinQueuedRows = 128;
    private static readonly CombatDenseNetwork network = new("Value", Inputs, Hidden, Hidden2, Outputs);
    internal static ReadOnlySpan<float> Parameters => network.Parameters;
    internal static ReadOnlySpan<float> DeviceParameters => network.DeviceParameters;
    internal delegate bool TryInfer(ReadOnlySpan<float> rows, Span<float> output);
    internal static TryInfer? Host;
    private static long cpuBatches;
    internal static long CpuBatches => Interlocked.Read(ref cpuBatches);

    internal static void Evaluate(ReadOnlySpan<float> rows, Span<float> output)
    {
        network.Validate(rows, output);
        if (rows.IsEmpty) return;
        if (Volatile.Read(ref Host) is { } infer && infer(rows, output)) return;
        network.Forward(rows, output);
        Interlocked.Increment(ref cpuBatches);
    }

    internal static void Simd(ReadOnlySpan<float> rows, Span<float> output)
    {
        network.Validate(rows, output);
        network.Forward(rows, output);
    }

    internal static void Scalar(ReadOnlySpan<float> rows, Span<float> output) => network.Scalar(rows, output);
}

// Common immutable parameters for the three ReLU networks. The embedded file is
// torch Linear order (W1,b1,W2,b2,W3,b3), little-endian FP32, no header.
// SIMD lanes and shader threads each own a neuron. Both share the transposed
// matrices below and accumulate features in exactly the scalar reference order.
internal sealed class CombatDenseNetwork
{
    private readonly int inputs, hidden, hidden2, outputs, parentWidth, b1, w2, b2, w3, b3;
    private readonly float[] weights, columns;
    internal ReadOnlySpan<float> Parameters => weights;
    internal ReadOnlySpan<float> DeviceParameters => columns;

    internal CombatDenseNetwork(string name, int inputs, int hidden, int hidden2, int outputs, int parentWidth = 0)
    {
        this.inputs = inputs;
        this.hidden = hidden;
        this.hidden2 = hidden2;
        this.outputs = outputs;
        this.parentWidth = parentWidth;
        b1 = inputs * hidden;
        w2 = b1 + hidden;
        b2 = w2 + hidden * hidden2;
        w3 = b2 + hidden2;
        b3 = w3 + hidden2 * outputs;
        using var stream = typeof(CombatDenseNetwork).Assembly.GetManifestResourceStream($"CombatSolver.Combat{name}Net.bin")
            ?? throw new InvalidDataException($"Missing embedded combat {name} network.");
        if (stream.Length != (b3 + outputs) * sizeof(float))
            throw new InvalidDataException($"Invalid {name} network length {stream.Length}.");
        weights = new float[b3 + outputs];
        var bytes = MemoryMarshal.AsBytes(weights.AsSpan());
        stream.ReadExactly(bytes);
        for (int i = 0; i < weights.Length; i++)
        {
            if (!BitConverter.IsLittleEndian)
                weights[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * sizeof(float))..]);
            if (!float.IsFinite(weights[i])) throw new InvalidDataException($"Non-finite {name} weight {i}.");
        }
        columns = (float[])weights.Clone();
        Transpose(0, inputs, hidden);
        Transpose(w2, hidden, hidden2);
        Transpose(w3, hidden2, outputs);
    }

    private void Transpose(int offset, int width, int neurons)
    {
        for (int i = 0; i < width; ++i)
            for (int j = 0; j < neurons; ++j)
                columns[offset + i * neurons + j] = weights[offset + j * width + i];
    }

    internal void Validate(ReadOnlySpan<float> rows, Span<float> scores)
    {
        if (rows.Length % inputs != 0 || scores.Length != rows.Length / inputs * outputs || rows.Overlaps(scores))
            throw new ArgumentException($"Expected disjoint {inputs}-float input and {outputs}-float output rows.");
    }

    internal void Scalar(ReadOnlySpan<float> rows, Span<float> scores)
    {
        Validate(rows, scores);
        Span<float> h1 = stackalloc float[hidden], h2 = stackalloc float[hidden2];
        while (!rows.IsEmpty)
        {
            ScalarLayer(rows[..inputs], 0, h1, true);
            ScalarLayer(h1, w2, h2, true);
            ScalarLayer(h2, w3, scores[..outputs], false);
            rows = rows[inputs..];
            scores = scores[outputs..];
        }
    }

    private void ScalarLayer(ReadOnlySpan<float> x, int offset, Span<float> y, bool relu)
    {
        int bias = offset + x.Length * y.Length;
        for (int h = 0; h < y.Length; h++)
        {
            float sum = weights[bias + h];
            for (int k = 0; k < x.Length; k++) sum += x[k] * weights[offset + h * x.Length + k];
            y[h] = relu ? MathF.Max(0, sum) : sum;
        }
    }

    internal void Prepare(ReadOnlySpan<float> state, Span<float> projection) =>
        Project(state, columns, columns.AsSpan(b1, hidden), projection, relu: false);

    // A policy batch may enter with b1 + W_state * state already computed.
    // Apply the first ReLU only after adding each action projection.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Forward(ReadOnlySpan<float> rows, Span<float> scores, ReadOnlySpan<float> parent = default)
    {
        int width = parent.IsEmpty ? inputs : inputs - parentWidth;
        ReadOnlySpan<float> seed = parent.IsEmpty ? columns.AsSpan(b1, hidden) : parent;
        var first = columns.AsSpan((inputs - width) * hidden, width * hidden);
        Span<float> h1 = stackalloc float[hidden], h2 = stackalloc float[hidden2];
        while (!rows.IsEmpty)
        {
            Project(rows[..width], first, seed, h1, relu: true);
            Project(h1, columns.AsSpan(w2), columns.AsSpan(b2, hidden2), h2, relu: true);
            ScalarLayer(h2, w3, scores[..outputs], false);
            for (int i = 0; i < outputs; ++i)
                if (!float.IsFinite(scores[i])) throw new InvalidOperationException("Non-finite combat network score.");
            rows = rows[width..];
            scores = scores[outputs..];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Project(ReadOnlySpan<float> x, ReadOnlySpan<float> matrix, ReadOnlySpan<float> seed,
        Span<float> result, bool relu)
    {
        int width = result.Length;
        if (matrix.Length < checked(x.Length * width) || seed.Length != width)
            throw new ArgumentException("Invalid projection dimensions.");
        int j = 0;
        if (Vector.IsHardwareAccelerated && width % Vector<float>.Count == 0)
        {
            var vectors = MemoryMarshal.Cast<float, Vector<float>>(matrix);
            var bias = MemoryMarshal.Cast<float, Vector<float>>(seed);
            var dst = MemoryMarshal.Cast<float, Vector<float>>(result);
            int stride = dst.Length;
            ref var m = ref MemoryMarshal.GetReference(vectors);
            // The bound above covers all four vector loads, including the last
            // feature. Choice's 24 neurons leave two vectors on NEON, three on AVX.
            for (; j + 3 < stride; j += 4)
            {
                var a = bias[j];
                var b = bias[j + 1];
                var c = bias[j + 2];
                var d = bias[j + 3];
                for (int i = 0; i < x.Length; i++)
                {
                    var factor = new Vector<float>(x[i]);
                    int k = i * stride + j;
                    a += Unsafe.Add(ref m, k) * factor;
                    b += Unsafe.Add(ref m, k + 1) * factor;
                    c += Unsafe.Add(ref m, k + 2) * factor;
                    d += Unsafe.Add(ref m, k + 3) * factor;
                }
                dst[j] = relu ? Vector.Max(Vector<float>.Zero, a) : a;
                dst[j + 1] = relu ? Vector.Max(Vector<float>.Zero, b) : b;
                dst[j + 2] = relu ? Vector.Max(Vector<float>.Zero, c) : c;
                dst[j + 3] = relu ? Vector.Max(Vector<float>.Zero, d) : d;
            }
            if (j + 1 < stride)
            {
                var a = bias[j];
                var b = bias[j + 1];
                for (int i = 0; i < x.Length; ++i)
                {
                    int k = i * stride + j;
                    var factor = new Vector<float>(x[i]);
                    a += Unsafe.Add(ref m, k) * factor;
                    b += Unsafe.Add(ref m, k + 1) * factor;
                }
                dst[j] = relu ? Vector.Max(Vector<float>.Zero, a) : a;
                dst[j + 1] = relu ? Vector.Max(Vector<float>.Zero, b) : b;
                j += 2;
            }
            if (j < stride)
            {
                var a = bias[j];
                for (int i = 0; i < x.Length; ++i)
                    a += Unsafe.Add(ref m, i * stride + j) * new Vector<float>(x[i]);
                dst[j] = relu ? Vector.Max(Vector<float>.Zero, a) : a;
            }
            return;
        }
        for (; j < width; ++j)
        {
            float sum = seed[j];
            for (int k = 0; k < x.Length; k++) sum += x[k] * matrix[k * width + j];
            result[j] = relu ? MathF.Max(0, sum) : sum;
        }
    }
}
