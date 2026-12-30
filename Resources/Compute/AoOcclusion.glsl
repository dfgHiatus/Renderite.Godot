#[compute]
#version 450

// How much of the light from all directions reaches each point, as far as the depth buffer shows it ("Practical Realtime Strategies for
// Accurate Indirect Occlusion", Jimenez et al. 2016). Same number of samples, noise and approximations as the effect unity's renderer
// uses (Amplify Occlusion 2, quality "low" at half the size, without normal maps)
#include "AoCommon.glslinc"

layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;
layout(set = 0, binding = 0) uniform sampler2D depths;
layout(set = 0, binding = 1) uniform sampler2D closest_depths;
layout(rg16f, set = 0, binding = 2) uniform restrict writeonly image2D result;

const float PI = 3.14159265;
const int DIRECTIONS = 2;
const int STEPS = 2;
const float MAX_RADIUS = 512.0;
// how much a surface behind the closest one still counts
const float THICKNESS = 0.98;
const float BIAS = 0.0025;

vec3 to_position(vec2 uv, float depth)
{
    return vec3(uv * parameters.view_from_uv.xy + parameters.view_from_uv.zw, 1.0) * get_distance(depth);
}
vec3 get_position(vec2 uv)
{
    return to_position(uv, textureLod(depths, flip(uv), 0.0).r);
}
vec3 get_closest_position(vec2 uv, float level)
{
    return to_position(uv, textureLod(closest_depths, flip(uv), level).r);
}

// from the neighbours, on each axis the closer one
vec3 get_normal(vec3 position, vec2 uv, vec2 texel)
{
    vec3 right = get_position(uv + vec2(texel.x, 0.0)) - position;
    vec3 left = position - get_position(uv - vec2(texel.x, 0.0));
    vec3 up = get_position(uv + vec2(0.0, texel.y)) - position;
    vec3 down = position - get_position(uv - vec2(0.0, texel.y));
    vec3 x = dot(right, right) < dot(left, left) ? right : left;
    vec3 y = dot(up, up) < dot(down, down) ? up : down;
    vec3 normal = -cross(x, y);
    float size = length(normal);
    return size > 0.0 ? normal / size : vec3(0.0, 0.0, -1.0);
}

// cosines of the angles between the view and the horizon, on both sides
vec2 get_horizon(vec2 uv, vec2 step_uv, float step_pixels, float first, vec3 position, vec3 view, float radius)
{
    vec2 horizon = vec2(-1.0);
    for (int i = 0; i < STEPS; i++)
    {
        vec2 offset = step_uv * max(step_pixels * (float(i) + first), 1.0 + float(i));
        vec3 a, b;
        if (i == 0)
        {
            a = get_position(uv + offset);
            b = get_position(uv - offset);
        }
        else
        {
            vec2 pixels = offset * parameters.size;
            float furthest = max(pixels.x, pixels.y);
            float level = furthest > 0.0 ? max(log2(furthest) * 0.7 - 2.0, 0.0) : 0.0;
            a = get_closest_position(uv + offset, level);
            b = get_closest_position(uv - offset, level);
        }
        a -= position;
        b -= position;
        vec2 squared = vec2(dot(a, a), dot(b, b));
        vec2 found = vec2(dot(a, view), dot(b, view)) * inversesqrt(squared + 0.0001);
        found = mix(found, horizon, clamp(squared * 2.0 / (radius * radius), 0.0, 1.0));
        horizon = mix(mix(found, horizon, THICKNESS), found, greaterThan(found, horizon));
    }
    return horizon;
}

void main()
{
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    ivec2 result_size = imageSize(result);
    if (any(greaterThanEqual(pixel, result_size))) return;

    vec2 uv = flip((vec2(pixel) + 0.5) / vec2(result_size));
    vec2 size = parameters.size * 0.5;
    vec2 texel = 1.0 / size;
    // the middle of a pixel of the depth and not a corner between four
    vec2 depth_uv = uv - 0.25 * texel;
    float depth = textureLod(depths, flip(depth_uv), 0.0).r;
    float dist = get_distance(depth);
    if (depth <= SKY_DEPTH || get_intensity(dist) < MIN_INTENSITY)
    {
        imageStore(result, pixel, vec4(1.0, SKY, 0.0, 0.0));
        return;
    }

    vec3 position = to_position(depth_uv, depth);
    vec3 normal = get_normal(position, depth_uv, texel);
    vec3 view = normalize(-position);
    float view_slope = dot(view.xy, view.xy);
    float radius = mix(4.0, 2.0, get_fade(dist));
    float step_pixels = max(min(radius * parameters.pixels_per_meter / dist, MAX_RADIUS), float(STEPS)) / (float(STEPS) + 1.0);

    ivec2 noise_pixel = ivec2(uv * size);
    float first = float((noise_pixel.y - noise_pixel.x) & 3) * 0.25;
    float turn = fract(52.9829189 * fract(dot(vec2(noise_pixel), vec2(0.06711056, 0.00583715))));

    float light = 0.0;
    for (int i = 0; i < DIRECTIONS; i++)
    {
        float angle = (float(i) + turn) * PI / float(DIRECTIONS);
        vec3 direction = vec3(cos(angle), sin(angle), 0.0);
        vec2 horizon = acos(clamp(get_horizon(uv, direction.xy * texel, step_pixels, first, position, view, radius), -1.0, 1.0));

        // the normal in the plane of this direction and the view
        vec3 side = normalize(cross(direction, view));
        vec3 projected = normal - side * dot(normal, side);
        float weight = length(projected) + 0.0001;
        float cosine = clamp(dot(projected, view) / weight, -1.0, 1.0);
        float gamma = -sign(dot(projected, cross(view, side))) * acos(cosine);

        vec2 angles = vec2(gamma + max(-horizon.x - gamma, -PI * 0.5), gamma + min(horizon.y - gamma, PI * 0.5));
        vec2 arc = cosine - cos(2.0 * angles - gamma) + 2.0 * angles * sin(gamma);
        // makes surfaces at the edge of the view that are seen from the side brighter
        float correction = dot(normal, cross(view, direction)) * view_slope;
        light += (weight + correction * correction) * 0.25 * (arc.x + arc.y + BIAS);
    }
    light = clamp(light / float(DIRECTIONS), 0.0, 1.0);
    imageStore(result, pixel, vec4(isnan(light) ? 1.0 : light, SKY * dist / parameters.depth_scale.z, 0.0, 0.0));
}
