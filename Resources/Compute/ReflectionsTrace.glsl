#[compute]
#version 450

// Finds what's reflected in each pixel of a square texture, by following the reflected ray through the depth buffer in steps of several
// pixels ("Efficient GPU Screen-Space Ray Tracing", McGuire and Mara). Behaves like the reflections of unity's post processing stack
// with its Medium preset, including things that aren't physically right: everything the ray gets behind counts as a hit, no matter how thin
// it is, and pixels without a hit keep their own color
layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D diffuse_light;
layout(set = 0, binding = 1) uniform sampler2D specular_light; // the probes' reflections, and the code for the specular color
layout(set = 0, binding = 2) uniform sampler2D depth_buffer;
layout(set = 0, binding = 3) uniform sampler2D normal_buffer;
layout(set = 0, binding = 4) uniform sampler2D marks; // what unity draws after the reflections
layout(set = 0, binding = 5, rgba16f) uniform restrict writeonly image2D result;

layout(push_constant, std430) uniform Parameters
{
    vec4 projection; // clip.x = view.x * x + view.z * y, clip.y = view.y * z + view.z * w
    vec2 depth_projection; // clip.z = view.z * x + y
    vec2 screen_size;
    float size;
    float padding0, padding1, padding2;
};

const float MAX_DISTANCE = 100.0;
const int STEPS = 32;
const float STRIDE = 16.0;
const float VIGNETTE = 0.5;

bool IsMarked(vec2 uv)
{
    return textureLod(marks, uv, 0.0).r > 0.5;
}
float Depth(vec2 uv)
{
    return IsMarked(uv) ? 0.0 : texelFetch(depth_buffer, clamp(ivec2(uv * screen_size), ivec2(0), ivec2(screen_size) - 1), 0).r;
}
float ViewZ(float depth)
{
    return -depth_projection.y / (depth + depth_projection.x);
}
vec3 ViewPosition(vec2 uv, float depth)
{
    float z = ViewZ(depth);
    vec2 clip = (uv * 2.0 - 1.0) * -z;
    return vec3((clip - z * projection.yw) / projection.xz, z);
}
vec2 ToPixel(vec3 position)
{
    vec2 clip = position.xy * projection.xz + position.z * projection.yw;
    return (clip / -position.z * 0.5 + 0.5) * size;
}
// the picture before anything transparent. unity draws the sky later, so it's black.
// alpha is 1 plus the number of lights in unity's deferred rendering, by accident. ReflectionsComposite.glsl turns that into how much of the
// probes' reflection is used where rays hit nothing: 3/4 without lights and everything with any. Nearly everything has a light
vec4 SceneColor(vec2 uv)
{
    // here it isn't known what's behind it
    if (IsMarked(uv)) return vec4(0.0, 0.0, 0.0, 2.0);
    if (Depth(uv) <= 0.0) return vec4(0.0, 0.0, 0.0, 1.0);
    return vec4(min(textureLod(diffuse_light, uv, 0.0).rgb + textureLod(specular_light, uv, 0.0).rgb, vec3(65000.0)), 2.0);
}

bool Trace(vec3 origin, vec3 direction, float noise, out vec2 uv, out float used)
{
    vec3 target = origin + direction * MAX_DISTANCE;
    vec2 from = ToPixel(origin), to = ToPixel(target);
    if (dot(to - from, to - from) <= 0.0001) to += 1.0 / size;
    // 1 / z and z / z are linear on the screen
    vec2 inverse = -1.0 / vec2(origin.z, target.z);
    vec2 delta = to - from;
    bool steep = abs(delta.x) < abs(delta.y);
    float pixels = steep ? abs(delta.y) : abs(delta.x);
    // x and y, 1 / z, and view z divided by that
    vec4 start = vec4(from, inverse.x, origin.z * inverse.x);
    vec4 change = vec4(delta, inverse.y - inverse.x, target.z * inverse.y - start.w) / pixels;
    change *= STRIDE * (1.0 - min(1.0, -origin.z * 0.01));

    vec4 current = start + change * noise;
    float deepest = 0.0;
    for (int i = 0; i < STEPS; i++)
    {
        current += change;
        float next = (current.w + change.w * 0.5) / (current.z + change.z * 0.5);
        deepest = min(deepest, next);
        uv = current.xy / size;
        if (deepest < ViewZ(Depth(uv)))
        {
            used = float(i + 1) / float(STEPS);
            return true;
        }
    }
    return false;
}

void main()
{
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(pixel, ivec2(size)))) return;
    vec2 uv = (vec2(pixel) + 0.5) / size;
    vec4 color = SceneColor(uv);

    float depth = Depth(uv);
    ivec2 screen_pixel = ivec2(uv * screen_size);
    if (depth > 0.0 && texelFetch(specular_light, screen_pixel, 0).a < 0.0)
    {
        vec3 position = ViewPosition(uv, depth);
        vec3 normal = normalize(texelFetch(normal_buffer, screen_pixel, 0).xyz * 2.0 - 1.0);
        vec3 direction = reflect(normalize(position), normal);
        vec2 hit;
        float used;
        // interleaved gradient noise
        float noise = fract(52.9829189 * fract(dot(vec2(pixel), vec2(0.06711056, 0.00583715))));
        if (position.z >= -MAX_DISTANCE && direction.z <= 0.0 && Trace(position, direction, noise, hit, used))
        {
            float border = min(min(hit.x, hit.y), 1.0 - max(hit.x, hit.y));
            vec2 center = abs(hit - 0.5) * VIGNETTE * vec2(screen_size.x / screen_size.y, 1.0);
            float strength = sqrt(clamp(border / 0.45625, 0.0, 1.0)) * pow(clamp(1.0 - dot(center, center), 0.0, 1.0), 5.0);
            color = vec4(SceneColor(hit).rgb * strength, used);
        }
    }
    imageStore(result, pixel, color);
}
