// Strip debug names for Metal argument buffers, as in ValueNetwork.hlsl.
// glslang -D -V --target-env vulkan1.0 -g0 -e main -S comp CandidatePressure.hlsl -o CandidatePressure.spv
struct Dimensions { uint count; uint stride; uint pad0; uint pad1; };
[[vk::push_constant]] ConstantBuffer<Dimensions> dims;
[[vk::binding(0, 0)]] StructuredBuffer<float> features;
[[vk::binding(1, 0)]] RWStructuredBuffer<float> scores;

[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= dims.count) return;
    float hp = features[i], block = features[dims.stride+i], threat = features[2*dims.stride+i];
    precise float sum = 0;
    [unroll] for (int k=1; k<=8; k++)
        sum += clamp(hp - max(0.0, threat*(k*0.25)-block), -32.0, 32.0);
    scores[i] = (sum + clamp(features[3*dims.stride+i], -64.0, 64.0)) / 1024.0;
}
