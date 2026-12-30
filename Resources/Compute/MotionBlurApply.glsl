#[compute]
#version 450

// Last step of the motion blur (MotionBlur.cs), with the same samples and weights as unity's: along the longest movement nearby and the pixel's
// own one. A sample counts if it's in front and moves far enough to get here, or if the background here moves far enough to get there
layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D color;
layout(set = 0, binding = 1) uniform sampler2D movement;
layout(set = 0, binding = 2) uniform sampler2D tiles;
layout(rgba16f, set = 0, binding = 3) uniform restrict writeonly image2D result;

layout(push_constant, std430) uniform Parameters
{
    ivec2 size;
    int tile_size;
    int pairs;
}
parameters;

// between 0 and 1, evenly spread among neighbors
float noise(vec2 position)
{
    return fract(52.9829189 * fract(dot(position, vec2(0.06711056, 0.00583715))));
}

void main()
{
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(pixel, parameters.size))) return;
    vec2 size = vec2(parameters.size);
    vec2 center = vec2(pixel) + 0.5;
    vec4 own_color = texelFetch(color, pixel, 0);

    // hides the edges of the tiles
    float angle = noise(center + vec2(2.0 * size.x, 0.0)) * 6.2831853;
    ivec2 tile = ivec2(floor(center / float(parameters.tile_size) + vec2(cos(angle), sin(angle)) * 0.25));
    vec2 longest = texelFetch(tiles, clamp(tile, ivec2(0), textureSize(tiles, 0) - 1), 0).rg;
    float reach = length(longest);
    if (reach < 2.0)
    {
        imageStore(result, pixel, own_color);
        return;
    }

    vec3 own = texelFetch(movement, pixel, 0).xyz;
    float own_length = max(length(own.xy), 0.5);
    vec2 second = own_length * 2.0 > reach ? own.xy * (reach / own_length) : longest;

    float pairs = floor(min(float(parameters.pairs), reach * 0.5));
    float width = 1.0 / pairs;
    float shift = (noise(center) - 0.5) * width;
    float background = max(own_length, 1.0);
    vec4 sum = vec4(0.0);
    for (int i = 0; i < int(pairs) * 2; i++)
    {
        // from the outside to the middle, both sides one after the other, and every second pair in the other direction
        int pair = i / 2;
        float t = 1.0 - (float(pair) + 0.5) * width;
        float signed_t = ((i & 1) == 1 ? -t : t) + shift;
        vec2 uv = (center + ((pair & 1) == 1 ? second : longest) * signed_t) / size;
        vec3 other = textureLod(movement, uv, 0.0).xyz;
        float in_front = own.z > 0.0 ? clamp((own.z - other.z) * 20.0 / own.z, 0.0, 1.0) : 0.0;
        float other_length = mix(background, length(other.xy), in_front);
        float weight = other_length > 0.0 ? clamp(other_length - reach * abs(signed_t), 0.0, 1.0) / other_length * (1.2 - t) : 0.0;
        sum += vec4(textureLod(color, uv, 0.0).rgb, 1.0) * weight;
        background = max(background, other_length);
    }
    sum += vec4(own_color.rgb, 1.0) * (1.2 / (background * pairs * 2.0));
    imageStore(result, pixel, vec4(sum.rgb / sum.a, own_color.a));
}
