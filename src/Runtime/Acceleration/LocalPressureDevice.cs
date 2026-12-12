using System.Numerics;
using System.Runtime.InteropServices;
using Godot;

namespace CombatSolver;

// A single owner thread creates, dispatches and frees both pipelines on one local RD.
internal sealed class LocalPressureDevice : IPressureDevice, IValueDevice
{
    private readonly RenderingDevice rd;
    private readonly Kernel pressure, value;
    public string Name => rd.GetDeviceName();

    internal LocalPressureDevice()
    {
        rd = RenderingServer.CreateLocalRenderingDevice() ?? throw new InvalidOperationException("Local RenderingDevice unavailable");
        try
        {
            if (rd.LimitGet(RenderingDevice.Limit.MaxPushConstantSize) < 16 ||
                rd.LimitGet(RenderingDevice.Limit.MaxStorageBuffersPerUniformSet) < 3 ||
                rd.LimitGet(RenderingDevice.Limit.MaxStorageBuffersPerShaderStage) < 3 ||
                rd.LimitGet(RenderingDevice.Limit.MaxComputeWorkgroupInvocations) < 64 ||
                rd.LimitGet(RenderingDevice.Limit.MaxComputeWorkgroupSizeX) < 64)
                throw new NotSupportedException("Unsupported compute limits");
            pressure = new Kernel(rd, "CombatSolver.CandidatePressure.spv", PressureBatch.Planes, 1, []);
            value = new Kernel(rd, "CombatSolver.ValueNetwork.spv", CombatValueNetwork.Inputs,
                CombatValueNetwork.Outputs, CombatValueNetwork.Parameters);
        }
        catch
        {
            pressure?.Dispose();
            rd.Free();
            throw;
        }
    }

    public void Score(PressureBatch b, bool checkGuard = false) =>
        pressure.Dispatch(b.Features.AsSpan(0, checked(PressureBatch.Planes * b.Stride)),
            b.Scores.AsSpan(0, b.Count), b.Stride, checkGuard);

    public void Infer(ReadOnlySpan<float> rows, Span<float> scores, bool checkGuard = false) =>
        value.Dispatch(rows, scores, 0, checkGuard);

    public void Dispose()
    {
        value.Dispose();
        pressure.Dispose();
        rd.Free();
    }

    private sealed class Kernel : IDisposable
    {
        private readonly RenderingDevice rd;
        private readonly int inputs, outputs;
        private Rid shader, pipeline, input, output, uniforms, weights;
        private int capacity;

        internal Kernel(RenderingDevice device, string resource, int inputs, int outputs, ReadOnlySpan<float> parameters)
        {
            rd = device;
            this.inputs = inputs;
            this.outputs = outputs;
            try
            {
                using var stream = typeof(LocalPressureDevice).Assembly.GetManifestResourceStream(resource)
                    ?? throw new InvalidDataException($"Missing compute shader {resource}");
                byte[] code = new byte[checked((int)stream.Length)];
                stream.ReadExactly(code);
                using var spirv = new RDShaderSpirV { BytecodeCompute = code };
                shader = rd.ShaderCreateFromSpirV(spirv);
                if (!shader.IsValid) throw new InvalidOperationException($"Shader creation failed: {resource}");
                pipeline = rd.ComputePipelineCreate(shader);
                if (!pipeline.IsValid || !rd.ComputePipelineIsValid(pipeline))
                    throw new InvalidOperationException($"Invalid compute pipeline: {resource}");
                if (!parameters.IsEmpty)
                {
                    byte[] bytes = MemoryMarshal.AsBytes(parameters).ToArray();
                    weights = rd.StorageBufferCreate((uint)bytes.Length, bytes);
                    if (!weights.IsValid) throw new InvalidOperationException("Value network upload failed");
                }
            }
            catch { Dispose(); throw; }
        }

        private void Reserve(int rows)
        {
            if (capacity >= rows) return;
            FreeBuffers();
            capacity = checked((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(rows, 128)));
            input = rd.StorageBufferCreate(checked((uint)(sizeof(float) * inputs * capacity)));
            output = rd.StorageBufferCreate(checked((uint)(sizeof(float) * outputs * capacity)));
            if (!input.IsValid || !output.IsValid) throw new InvalidOperationException("Storage buffer allocation failed");
            using var a = Binding(0, input);
            using var b = Binding(1, output);
            using var c = weights.IsValid ? Binding(2, weights) : null;
            var bindings = new Godot.Collections.Array<RDUniform> { a, b };
            if (c != null) bindings.Add(c);
            uniforms = rd.UniformSetCreate(bindings, shader, 0);
            if (!uniforms.IsValid || !rd.UniformSetIsValid(uniforms))
                throw new InvalidOperationException("Invalid compute descriptors");
        }

        private static RDUniform Binding(int binding, Rid buffer)
        {
            var uniform = new RDUniform { UniformType = RenderingDevice.UniformType.StorageBuffer, Binding = binding };
            uniform.AddId(buffer);
            return uniform;
        }

        internal void Dispatch(ReadOnlySpan<float> features, Span<float> scores, int stride, bool checkGuard)
        {
            int count = scores.Length / outputs;
            if (count == 0) return;
            uint groups = checked(((uint)count + 63) / 64);
            if (groups > rd.LimitGet(RenderingDevice.Limit.MaxComputeWorkgroupCountX))
                throw new NotSupportedException("Dispatch exceeds device workgroup count");
            Reserve(Math.Max(count, stride));
            var data = MemoryMarshal.AsBytes(features);
            if (rd.BufferUpdate(input, 0, (uint)data.Length, data) != Error.Ok)
                throw new InvalidOperationException("Compute input upload failed");
            if (checkGuard)
            {
                var sentinel = new float[capacity * outputs];
                Array.Fill(sentinel, -76543f);
                if (rd.BufferUpdate(output, 0, (uint)(sentinel.Length * sizeof(float)),
                    MemoryMarshal.AsBytes(sentinel.AsSpan())) != Error.Ok)
                    throw new InvalidOperationException("Tail guard upload failed");
            }
            long list = rd.ComputeListBegin();
            rd.ComputeListBindComputePipeline(list, pipeline);
            rd.ComputeListBindUniformSet(list, uniforms, 0);
            Span<uint> dimensions = stackalloc uint[] { (uint)count, (uint)stride, 0, 0 };
            rd.ComputeListSetPushConstant(list, MemoryMarshal.AsBytes(dimensions), 16);
            rd.ComputeListDispatch(list, groups, 1, 1);
            rd.ComputeListEnd();
            rd.Submit();
            rd.Sync();
            int n = checkGuard ? capacity * outputs : scores.Length;
            byte[] bytes = rd.BufferGetData(output, 0, checked((uint)(sizeof(float) * n)));
            if (bytes.Length != sizeof(float) * n) throw new InvalidDataException("Incomplete compute readback");
            var result = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
            if (checkGuard)
                foreach (float v in result[scores.Length..])
                    if (v != -76543f) throw new InvalidDataException("Compute tail guard overwritten");
            result[..scores.Length].CopyTo(scores);
        }

        private void Free(ref Rid id)
        {
            if (id.IsValid) rd.FreeRid(id);
            id = default;
        }

        private void FreeBuffers()
        {
            Free(ref uniforms);
            Free(ref output);
            Free(ref input);
            capacity = 0;
        }

        public void Dispose()
        {
            FreeBuffers();
            Free(ref weights);
            Free(ref pipeline);
            Free(ref shader);
        }
    }
}
