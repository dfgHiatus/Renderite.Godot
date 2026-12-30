// Gives ScreenReflections.cs what it needs to replace the probe's reflection: that reflection alone, and the specular color.
// Godot has no G-buffer, but it can draw specular light to a texture of its own, with METALLIC in the alpha channel. So all other light
// becomes diffuse light, and METALLIC is a number for the specular color. The sum is the same as without this, for cameras that
// don't draw specular light separately
#ifndef RESONITE_SURFACE_DATA
#define RESONITE_SURFACE_DATA
#define SURFACE_DATA

global uniform bool renderite_surface_data;

// a specular color as a negative number that a 16 bit float stores exactly: 46 levels of brightness, and 22 of red and green compared to
// the sum of the channels. 0.04 and all greys have no error in their hue. normal materials never have a negative METALLIC.
// ReflectionsComposite.glsl has the opposite
float PackSpecular(vec3 color)
{
    float sum = color.r + color.g + color.b;
    int brightness = int(round(sqrt(clamp(sum / 3.0, 0.0, 1.0)) * 45.0));
    vec2 hue = sum > 1e-5 ? color.rg / sum : vec2(1.0 / 3.0);
    int r = int(round(hue.r * 21.0));
    int g = min(int(round(hue.g * 21.0)), 21 - r);
    int code = brightness + 46 * (r * (45 - r) / 2 + g);
    return -uintBitsToFloat((uint(code / 1024 + 114) << 23u) | (uint(code % 1024) << 13u));
}

// before PBSResolveAmbient changes l
#define PBSReadSurface(l, ndv, occlusion) \
    vec3 surfaceReflection = PBSReflection(l, ndv, occlusion);

// after ApplyProbes. godot's reflection is RADIANCE without any factor if f0 is exactly 1, which it is with these ALBEDO and SPECULAR,
// no matter what METALLIC is
#define PBSApplySurfaceData(l, occlusion) \
    if (renderite_surface_data && renderite_probe_count >= 0) \
    { \
        METALLIC = PackSpecular(l.specularColor * occlusion); \
        RADIANCE.rgb *= surfaceReflection; \
        IRRADIANCE.rgb *= l.diffuseColor * occlusion / (1.0 - METALLIC); \
        ALBEDO = vec3(1.0); \
        SPECULAR = 2.5; \
        PBSResetOcclusion \
    }

#if defined(_OCCLUSION) || defined(PBS_USE_OCCLUSION)
#define PBSResetOcclusion AO = 1.0;
#else
#define PBSResetOcclusion
#endif

#endif
