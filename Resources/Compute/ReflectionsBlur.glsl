#[compute]
#version 450

// Half of the size and blurred, in one direction at a time. Each mip is made from the one before
layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D source;
layout(set = 0, binding = 1, rgba16f) uniform restrict writeonly image2D result;

layout(push_constant, std430) uniform Parameters
{
    ivec2 result_size;
    ivec2 direction;
};

void main()
{
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(pixel, result_size))) return;
    // the filter averages two pixels of the source at each of these positions
    vec2 uv = (vec2(pixel) + 0.5) / vec2(result_size);
    vec2 offset = vec2(direction) / vec2(result_size);
    const float weights[5] = { 0.2734375, 0.21875, 0.109375, 0.03125, 0.00390625 };
    vec4 color = textureLod(source, uv, 0.0) * weights[0];
    for (int i = 1; i < 5; i++) color += (textureLod(source, uv + offset * float(i), 0.0) + textureLod(source, uv - offset * float(i), 0.0)) * weights[i];
    imageStore(result, pixel, color);
}
