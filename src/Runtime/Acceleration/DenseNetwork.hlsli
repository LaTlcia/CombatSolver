// glslang -D -V --target-env vulkan1.0 -g0 -e main -S comp ValueNetwork.hlsl -o ValueNetwork.spv
// Also compile PolicyNetwork and ChoiceNetwork. Strip names for Metal argument buffers.
// One 32-thread workgroup shares a candidate. Matrices are transposed once at
// load time, so adjacent lanes read adjacent weights in feature order.
struct Dimensions { uint count; uint end1; uint end2; uint end3; };
[[vk::push_constant]] ConstantBuffer<Dimensions> dims;
[[vk::binding(0, 0)]] StructuredBuffer<float> features;
[[vk::binding(1, 0)]] RWStructuredBuffer<float> scores;
[[vk::binding(2, 0)]] StructuredBuffer<float> weights;

static const uint B1 = INPUTS * HIDDEN;
static const uint W2 = B1 + HIDDEN;
static const uint B2 = W2 + HIDDEN * HIDDEN2;
static const uint W3 = B2 + HIDDEN2;
static const uint B3 = W3 + HIDDEN2 * OUTPUTS;
groupshared float first[HIDDEN];
groupshared float second[HIDDEN2];

// Round the product and the sum separately to match CPU SIMD. Explicit
// MADs avoid the unoptimised precision helpers emitted for 'precise' by
// SPIRV-Cross on Metal.
float Accumulate(float sum, float weight, float x)
{
    return mad(1.0f, mad(weight, x, 0.0f), sum);
}

void EvaluateRow(uint row, uint lane)
{
    if (row >= dims.count) return;

    for (uint j = lane; j < HIDDEN; j += 32)
    {
        float sum = weights[B1 + j];
        for (uint i = 0; i < INPUTS; ++i)
            sum = Accumulate(sum, weights[i * HIDDEN + j], features[row * INPUTS + i]);
        first[j] = max(sum, 0.0f);
    }
    GroupMemoryBarrierWithGroupSync();
    for (uint k = lane; k < HIDDEN2; k += 32)
    {
        float sum = weights[B2 + k];
        for (uint i = 0; i < HIDDEN; ++i)
            sum = Accumulate(sum, weights[W2 + i * HIDDEN2 + k], first[i]);
        second[k] = max(sum, 0.0f);
    }
    GroupMemoryBarrierWithGroupSync();
    if (lane < OUTPUTS)
    {
        float sum = weights[B3 + lane];
        for (uint i = 0; i < HIDDEN2; ++i)
            sum = Accumulate(sum, weights[W3 + i * OUTPUTS + lane], second[i]);
        scores[row * OUTPUTS + lane] = sum;
    }
}

#ifndef POLICY_BATCH
[numthreads(32, 1, 1)]
void main(uint3 group : SV_GroupID, uint lane : SV_GroupIndex)
{
    EvaluateRow(group.x, lane);
}
#endif
