#[compute]
#version 450

// Copies the picture, because the motion blur (MotionBlur.cs) can't read and write the same one
layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D source;
layout(rgba16f, set = 0, binding = 1) uniform restrict writeonly image2D result;

void main()
{
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    if (all(lessThan(pixel, textureSize(source, 0)))) imageStore(result, pixel, texelFetch(source, pixel, 0));
}
