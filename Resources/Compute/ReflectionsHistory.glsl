#[compute]
#version 450

// Blends the reflections with those of the frame before, as far as they're possible now
layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D traced;
layout(set = 0, binding = 1) uniform sampler2D history;
layout(set = 0, binding = 2) uniform sampler2D velocity_buffer; // from this position to the one of the frame before
layout(set = 0, binding = 3, rgba16f) uniform restrict writeonly image2D result;

layout(push_constant, std430) uniform Parameters
{
    int size;
    int has_history;
    int padding0, padding1;
};

void main()
{
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    if (pixel.x >= size || pixel.y >= size) return;
    vec2 uv = (vec2(pixel) + 0.5) / float(size);
    vec4 color = texelFetch(traced, pixel, 0);
    vec4 low = color, high = color;
    for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            vec4 neighbour = texelFetch(traced, clamp(pixel + ivec2(x, y), ivec2(0), ivec2(size - 1)), 0);
            low = min(low, neighbour);
            high = max(high, neighbour);
        }
    vec4 old = has_history != 0 ? textureLod(history, uv + textureLod(velocity_buffer, uv, 0.0).xy, 0.0) : color;
    old = clamp(old, low, high);
    // alpha is how far the ray went. unity replaces the new one with a number for the speed, which is only above 0 for more than a whole
    // screen per frame
    color.a = 0.0;
    imageStore(result, pixel, mix(color, old, clamp(mix(0.95, 0.7, old.a * 100.0), 0.7, 0.95)));
}
