#define INPUTS 96
#define HIDDEN 64
#define HIDDEN2 32
#define OUTPUTS 1
#define POLICY_BATCH
#include "DenseNetwork.hlsli"

// Each component of a vector owns one sibling action. Reuse the parent
// preactivation before either ReLU. Up to four queued parents may share a
// dispatch. Each parent contributes 64 floats followed by N 32-float
// actions. Partial groups never read the next parent's action. An all-zero
// list of boundaries selects the independent 96-float reference path.
groupshared float4 siblings[HIDDEN];
groupshared float4 answers[HIDDEN2];

float4 Accumulate4(float4 sum, float weight, float4 x)
{
    return mad(1.0f, mad(weight, x, 0.0f), sum);
}

[numthreads(32, 1, 1)]
void main(uint3 group : SV_GroupID, uint lane : SV_GroupIndex)
{
    if (dims.end1 == 0)
    {
        EvaluateRow(group.x, lane);
        return;
    }
    uint g = group.x;
    uint start = 0, end = dims.end1, parentIndex = 0;
    if (g >= (end - start + 3) / 4)
    {
        g -= (end - start + 3) / 4;
        start = end;
        end = dims.end2;
        parentIndex = 1;
    }
    if (g >= (end - start + 3) / 4)
    {
        g -= (end - start + 3) / 4;
        start = end;
        end = dims.end3;
        parentIndex = 2;
    }
    if (g >= (end - start + 3) / 4)
    {
        g -= (end - start + 3) / 4;
        start = end;
        end = dims.count;
        parentIndex = 3;
    }
    uint row = start + g * 4;
    if (row >= end) return;
    uint parentOffset = parentIndex * 64 + start * 32;
    uint4 offsets = (parentIndex + 1) * 64 + min(row + uint4(0, 1, 2, 3), end - 1) * 32;
    for (uint j = lane; j < HIDDEN; j += 32)
    {
        float parent = weights[B1 + j];
        for (uint i = 0; i < 64; ++i)
            parent = Accumulate(parent, weights[i * HIDDEN + j], features[parentOffset + i]);
        float4 sum = parent;
        for (uint k = 0; k < 32; ++k)
        {
            float4 action = float4(features[offsets.x + k], features[offsets.y + k],
                                   features[offsets.z + k], features[offsets.w + k]);
            sum = Accumulate4(sum, weights[(k + 64) * HIDDEN + j], action);
        }
        siblings[j] = max(sum, 0.0f);
    }
    GroupMemoryBarrierWithGroupSync();
    float4 hidden = weights[B2 + lane];
    for (uint i = 0; i < HIDDEN; ++i)
        hidden = Accumulate4(hidden, weights[W2 + i * HIDDEN2 + lane], siblings[i]);
    answers[lane] = max(hidden, 0.0f);
    GroupMemoryBarrierWithGroupSync();
    if (lane == 0)
    {
        float4 result = weights[B3];
        for (uint i = 0; i < HIDDEN2; ++i)
            result = Accumulate4(result, weights[W3 + i], answers[i]);
        scores[row] = result.x;
        if (row + 1 < end) scores[row + 1] = result.y;
        if (row + 2 < end) scores[row + 2] = result.z;
        if (row + 3 < end) scores[row + 3] = result.w;
    }
}
