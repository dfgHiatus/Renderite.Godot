#[compute]
#version 450

// Second and third step of the motion blur (MotionBlur.cs): the longest movement in a square of the source. First of the blocks in each
// tile, which are as large as the longest blur, then of the tiles around each tile
layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D source;
layout(rg16f, set = 0, binding = 1) uniform restrict writeonly image2D result;

layout(push_constant, std430) uniform Parameters
{
    ivec2 size;
    // source pixels per target pixel, and how many are read from there on
    int step;
    int count;
    int offset;
    // the middle one wins if others are about as long
    float preference;
}
parameters;

void main()
{
    ivec2 target = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(target, parameters.size))) return;
    ivec2 first = target * parameters.step + parameters.offset;
    ivec2 last = textureSize(source, 0) - 1;
    vec2 longest = vec2(0.0);
    float record = 0.0;
    for (int y = 0; y < parameters.count; y++)
        for (int x = 0; x < parameters.count; x++)
        {
            ivec2 position = first + ivec2(x, y);
            if (any(lessThan(position, ivec2(0))) || any(greaterThan(position, last))) continue;
            vec2 movement = texelFetch(source, position, 0).rg;
            float value = length(movement) * (position == target ? parameters.preference : 1.0);
            if (value <= record) continue;
            record = value;
            // unity weights the middle one by making it longer, and all of them shorter again at the end
            longest = position == target ? movement : movement / parameters.preference;
        }
    imageStore(result, target, vec4(longest, 0.0, 0.0));
}
