#[compute]
#version 450

// Replaces the probes' reflections with the ones on the screen. Rougher surfaces use blurrier mips, and it fades back to the probes
// for steep views (above 45 degrees) and rays that went far or hit nothing, like in unity.
// The specular light is added here, so that later effects see the whole picture, and godot adds nothing
layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

layout(set = 0, binding = 0) uniform sampler2D depth_buffer;
layout(set = 0, binding = 1) uniform sampler2D normal_buffer;
layout(set = 0, binding = 2) uniform sampler2D reflections;
layout(set = 0, binding = 3) uniform sampler2D marks;
layout(set = 0, binding = 4, rgba16f) uniform restrict image2D diffuse_light;
layout(set = 0, binding = 5, rgba16f) uniform restrict image2D specular_light;

layout(push_constant, std430) uniform Parameters
{
    vec4 projection; // see ReflectionsTrace.glsl
    vec2 depth_projection;
    vec2 screen_size;
    float blur_levels;
    float padding0, padding1, padding2;
};

const float DISTANCE_FADE = 0.5;

// the opposite of PackSpecular in ResoniteSurfaceData.gdshaderinc
vec3 UnpackSpecular(float metallic)
{
    int code = int(packHalf2x16(vec2(-metallic, 0.0)) & 0xFFFFu) - 2048;
    float brightness = float(code % 46) / 45.0;
    int hue = code / 46, r = 0;
    while (r < 21 && hue >= 22 - r) hue -= 22 - r++;
    vec3 color = vec3(r, hue, 21 - r - hue) / 21.0;
    return min(color * brightness * brightness * 3.0, vec3(1.0));
}

void main()
{
    ivec2 pixel = ivec2(gl_GlobalInvocationID.xy);
    if (any(greaterThanEqual(pixel, ivec2(screen_size)))) return;
    float depth = texelFetch(depth_buffer, pixel, 0).r;
    vec4 color = imageLoad(diffuse_light, pixel);
    vec4 specular = imageLoad(specular_light, pixel);
    color.rgb += specular.rgb;
    if (depth > 0.0) color.a = 1.0; // godot leaves it at 0 when it draws the specular light separately

    vec2 uv = (vec2(pixel) + 0.5) / screen_size;
    if (depth > 0.0 && specular.a < 0.0 && textureLod(marks, uv, 0.0).r < 0.5)
    {
        float z = -depth_projection.y / (depth + depth_projection.x);
        vec3 view = -normalize(vec3(((uv * 2.0 - 1.0) * -z - z * projection.yw) / projection.xz, z));
        vec4 surface = texelFetch(normal_buffer, pixel, 0);
        vec3 normal = normalize(surface.xyz * 2.0 - 1.0);
        float roughness = (surface.a > 0.5 ? 1.0 - surface.a : surface.a) * (255.0 / 127.0);
        float squared = roughness * roughness;
        float ndv = abs(dot(normal, view));
        float strength = clamp(2.0 - 4.0 * ndv * ndv, 0.0, 1.0);

        vec4 reflection = textureLod(reflections, uv, squared * (blur_levels - 1.0) + 1.0);
        float traveled = 3.0 * reflection.a * reflection.a;
        strength *= 1.0 - clamp(traveled * smoothstep(0.5, 1.0, traveled) * DISTANCE_FADE, 0.0, 1.0);

        // the specular color is already darkened by the occlusion map. nothing that isn't occluded is below 0.04
        vec3 specular_color = UnpackSpecular(specular.a);
        float occlusion = clamp((specular_color.r + specular_color.g + specular_color.b) / 0.12, 0.0, 1.0);
        float reflectivity = max(specular_color.r, max(specular_color.g, specular_color.b)) / max(occlusion, 1e-3);
        vec3 fresnel = mix(specular_color, vec3(clamp(1.0 - roughness + reflectivity, 0.0, 1.0) * occlusion), pow(1.0 - min(ndv, 1.0), 5.0));
        color.rgb = max(color.rgb + (reflection.rgb * fresnel / (squared * squared + 1.0) - specular.rgb) * strength, vec3(0.0));
    }
    imageStore(diffuse_light, pixel, color);
    imageStore(specular_light, pixel, vec4(0.0));
}
