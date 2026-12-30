#[vertex]
#version 450

void main()
{
    gl_Position = vec4(gl_VertexIndex == 1 ? 3.0 : -1.0, gl_VertexIndex == 2 ? 3.0 : -1.0, 0.0, 1.0);
}

#[fragment]
#version 450

// Multiplies the picture with the occlusion. It has half the size, so this takes the pixels around with a similar depth
#include "AoCommon.glslinc"

layout(set = 0, binding = 0) uniform sampler2D depths;
layout(set = 0, binding = 1) uniform sampler2D occlusion;
layout(location = 0) out vec4 result;

float to_depth(float stored)
{
    float dist = stored / SKY * parameters.depth_scale.z;
    return (1.0 / dist - parameters.depth_scale.y) / parameters.depth_scale.x;
}

void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    float depth = texelFetch(depths, pixel, 0).r;
    float dist = get_distance(depth);
    if (depth <= SKY_DEPTH || get_intensity(dist) < MIN_INTENSITY) discard;

    ivec2 size = textureSize(occlusion, 0);
    vec2 position = flip((vec2(pixel) + 0.5) / parameters.size) * vec2(size);
    ivec2 center = ivec2(floor(position));
    vec2 part = fract(position);
    ivec2 offsets[4] = ivec2[](ivec2(0), ivec2(-1, 0), ivec2(1, 0), ivec2(0, part.y < 0.5 ? -1 : 1));
    vec4 weights = vec4(part.x * part.y + 0.5, 1.0 - part.x, part.x, 0.8);
    float sum = 0.0, total = 0.0;
    for (int i = 0; i < 4; i++)
    {
        ivec2 other = clamp(center + offsets[i], ivec2(0), size - 1);
        vec2 value = texelFetch(occlusion, ivec2(other.x, size.y - 1 - other.y), 0).rg;
        float similar = clamp(1.0 / (abs(to_depth(value.y) - depth) * 32768.0 + 0.95), 0.0, 1.0);
        float weight = similar * similar * weights[i];
        sum += value.x * weight;
        total += weight;
    }
    float light = pow(clamp(sum / total, 0.0, 1.0), mix(0.6, 1.0, get_fade(dist)));
    result = vec4(vec3(mix(1.0, light, get_intensity(dist))), 1.0);
}
