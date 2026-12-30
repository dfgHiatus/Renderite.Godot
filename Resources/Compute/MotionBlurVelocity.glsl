#[compute]
#version 450

// First step of the motion blur (MotionBlur.cs): how far every pixel moves while the shutter is open, and the longest movement of 8x8 pixels
layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D color;
layout(set = 0, binding = 1) uniform sampler2D depth;
layout(set = 0, binding = 2) uniform sampler2D velocity;
layout(rgba16f, set = 0, binding = 3) uniform restrict writeonly image2D color_copy;
// x and y: movement in pixels, z: distance from 0 to 1
layout(rgba16f, set = 0, binding = 4) uniform restrict writeonly image2D movement;
layout(rg16f, set = 0, binding = 5) uniform restrict writeonly image2D blocks;

layout(push_constant, std430) uniform Parameters
{
    // from the clip space of this frame to the one before
    mat4 reprojection;
    ivec2 size;
    // of the longest movement, in pixels
    float limit;
    float scale;
    float near;
    float far;
    int orthographic;
    int has_velocity;
}
parameters;

shared vec2 group[64];

void main()
{
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    vec2 result = vec2(0.0);
    if (all(lessThan(pixel, parameters.size)))
    {
        float z = texelFetch(depth, pixel, 0).r;
        vec2 moved = vec2(0.0);
        // godot leaves 0 where nothing opaque was drawn
        if (parameters.has_velocity != 0 && z > 0.0) moved = texelFetch(velocity, pixel, 0).rg;
        if (moved == vec2(0.0))
        {
            vec2 position = (vec2(pixel) + 0.5) / vec2(parameters.size) * 2.0 - 1.0;
            vec4 before = parameters.reprojection * vec4(position, z, 1.0);
            // what was behind the camera has no position on the screen
            if (before.w > 0.0) moved = (before.xy / before.w - position) * 0.5;
        }
        result = moved * vec2(parameters.size) * parameters.scale;
        if (any(isnan(result)) || any(isinf(result))) result = vec2(0.0);
        result /= max(1.0, length(result) / parameters.limit);

        // godot's depth is 1 at the near plane
        float range = parameters.far - parameters.near;
        float meters = parameters.orthographic != 0 ? parameters.far - z * range : parameters.near * parameters.far / (z * range + parameters.near);
        // unity keeps it in 10 bits, which decides what counts as in front of something else
        float distance = round(clamp(meters / parameters.far, 0.0, 1.0) * 1023.0) / 1023.0;
        imageStore(movement, pixel, vec4(result, distance, 0.0));
        imageStore(color_copy, pixel, texelFetch(color, pixel, 0));
    }

    group[gl_LocalInvocationIndex] = result;
    memoryBarrierShared();
    barrier();
    if (gl_LocalInvocationIndex != 0) return;
    vec2 longest = vec2(0.0);
    for (int i = 0; i < 64; i++)
        if (dot(group[i], group[i]) > dot(longest, longest)) longest = group[i];
    imageStore(blocks, ivec2(gl_WorkGroupID.xy), vec4(longest, 0.0, 0.0));
}
