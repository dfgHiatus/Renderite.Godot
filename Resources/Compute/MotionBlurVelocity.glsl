#[compute]
#version 450

// First step of the motion blur (MotionBlur.cs): how far every pixel moves while the shutter is open, and the longest movement of 8x8 pixels
layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D depth;
layout(set = 0, binding = 1) uniform sampler2D velocity;
// x and y: movement in pixels, z: distance from 0 to 1
layout(rgba16f, set = 0, binding = 2) uniform restrict writeonly image2D movement;
layout(rg16f, set = 0, binding = 3) uniform restrict writeonly image2D blocks;

layout(push_constant, std430) uniform Parameters
{
    // from the clip space of this frame to the one before
    mat4 reprojection;
    ivec2 size;
    // of the longest movement, in pixels
    float limit;
    float scale;
    // the row of the projection that makes the depth, for z and for 1
    vec2 depth_row;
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
        // godot's has both the movement of the camera and of the objects, but nothing for the sky
        if (parameters.has_velocity != 0 && z > 0.0) moved = texelFetch(velocity, pixel, 0).rg;
        else
        {
            vec2 position = (vec2(pixel) + 0.5) / vec2(parameters.size) * 2.0 - 1.0;
            vec4 before = parameters.reprojection * vec4(position, z, 1.0);
            // what was behind the camera has no position on the screen
            if (before.w > 0.0) moved = (before.xy / before.w - position) * 0.5;
        }
        result = moved * vec2(parameters.size) * parameters.scale;
        if (any(isnan(result)) || any(isinf(result))) result = vec2(0.0);
        result /= max(1.0, length(result) / parameters.limit);

        // godot's depth is 1 at the near plane. this is 0 at the camera and 1 at the far plane
        float distance = parameters.orthographic != 0 ? 1.0 - z / parameters.depth_row.y : parameters.depth_row.x / (z + parameters.depth_row.x);
        // unity keeps it in 10 bits, which decides what counts as in front of something else
        distance = round(clamp(distance, 0.0, 1.0) * 1023.0) / 1023.0;
        imageStore(movement, pixel, vec4(result, distance, 0.0));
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
