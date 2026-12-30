#[compute]
#version 450

// Level 0 is a copy of the depth, which AoMarks removes surfaces from. Each one after it has half the size, with the closest depth
#include "AoCommon.glslinc"

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;
layout(set = 0, binding = 0) uniform sampler2D source;
layout(r32f, set = 0, binding = 1) uniform restrict writeonly image2D result;

void main()
{
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    ivec2 size = imageSize(result);
    if (any(greaterThanEqual(pixel, size))) return;
    if (parameters.direction.x == 0.0)
    {
        imageStore(result, pixel, vec4(texelFetch(source, pixel, 0).r));
        return;
    }
    // unity's effect takes four pixels that are one further to the top right than they should be. that adds up with every level, and is
    // needed for the same result
    ivec2 last = textureSize(source, 0) - 1;
    vec2 middle = flip((vec2(pixel) + 0.5) / vec2(size)) * vec2(last + 1);
    ivec2 corner = ivec2(floor(middle));
    float depth = 0.0;
    for (int i = 0; i < 4; i++)
    {
        ivec2 other = clamp(corner + ivec2(i & 1, i >> 1), ivec2(0), last);
        depth = max(depth, texelFetch(source, ivec2(other.x, last.y - other.y), 0).r);
    }
    imageStore(result, pixel, vec4(depth));
}
