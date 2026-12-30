#[compute]
#version 450

// Blurs the occlusion in one direction, but not across edges
#include "AoCommon.glslinc"

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;
layout(set = 0, binding = 0) uniform sampler2D source;
layout(rg16f, set = 0, binding = 1) uniform restrict writeonly image2D result;

const float OFFSETS[4] = float[](1.1, 2.2, 3.3, 4.5);

void main()
{
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    ivec2 size = imageSize(result);
    if (any(greaterThanEqual(pixel, size))) return;

    vec2 uv = (vec2(pixel) + 0.5) / vec2(size);
    vec2 center = textureLod(source, uv, 0.0).rg;
    float to_meters = parameters.depth_scale.z / SKY;
    float sharpness = 300.0 * to_meters * (clamp(1.0 - center.y * to_meters, 0.0, 1.0) + 0.01);
    float sum = center.x, weights = 1.0;
    for (int i = 0; i < 4; i++)
    {
        vec2 offset = parameters.direction / vec2(size) * OFFSETS[i];
        float width = float((i + 1) * (i + 1)) * 2.0 / 64.0;
        for (int side = -1; side <= 1; side += 2)
        {
            vec2 other = textureLod(source, uv + offset * float(side), 0.0).rg;
            float difference = (center.y - other.y) * sharpness;
            float weight = exp2(-width - difference * difference);
            sum += other.x * weight;
            weights += weight;
        }
    }
    imageStore(result, pixel, vec4(sum / weights, center.y, 0.0, 0.0));
}
