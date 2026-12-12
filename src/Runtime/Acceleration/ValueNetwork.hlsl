// -g0 keeps Metal argument buffer fields from hiding the shared storage buffer type.
// glslang -D -V --target-env vulkan1.0 -g0 -e main -S comp ValueNetwork.hlsl -o ValueNetwork.spv
// FP32: W1[32,64], b1[32], W2[2,32], b2[2]. One invocation per candidate.
struct Dimensions { uint count; uint pad0; uint pad1; uint pad2; };
[[vk::push_constant]] ConstantBuffer<Dimensions> dims;
[[vk::binding(0, 0)]] StructuredBuffer<float> features;
[[vk::binding(1, 0)]] RWStructuredBuffer<float> scores;
[[vk::binding(2, 0)]] StructuredBuffer<float> weights;

[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint row = id.x;
    if (row >= dims.count) return;

    float x[64];
    [unroll] for (uint i = 0; i < 64; ++i)
        x[i] = features[row * 64 + i];
    precise float win = weights[2144];
    precise float loss = weights[2145];
    [loop] for (uint h = 0; h < 32; ++h)
    {
        precise float sum = weights[2048 + h];
        [unroll] for (uint k = 0; k < 64; ++k)
            sum += weights[h * 64 + k] * x[k];
        float activation = max(0.0f, sum);
        win += weights[2080 + h] * activation;
        loss += weights[2112 + h] * activation;
    }
    scores[2 * row] = win;
    scores[2 * row + 1] = loss;
}
