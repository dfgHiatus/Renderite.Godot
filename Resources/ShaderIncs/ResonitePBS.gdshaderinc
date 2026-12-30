// Shared helpers for porting unity's Standard / StandardSpecular lighting to godot.
// Requires ResoniteIncludes.gdshaderinc to be included first.
#ifndef RESONITE_PBS
#define RESONITE_PBS

// godot's NORMAL_MAP takes a [0,1] encoded tangent space normal and rebuilds Z from XY,
// while UnpackScaleNormal returns a [-1,1] unity style normal
#define SetNormalMap(n) NORMAL_MAP = (n) * 0.5 + 0.5

// tangent space normal (unity o.Normal) to godot's view space, usable in fragment() only
#define TangentToViewNormal(n) normalize(TANGENT * (n).x + BINORMAL * (n).y + NORMAL * (n).z)

// godot space <-> unity space for positions and directions, both world and object space.
// MeshAsset and TransformHelpers flip the X axis when converting from unity, so anything compared against unity space
// uniforms (slice planes, points, directions) has to be flipped back. the conversion is its own inverse
#define UnitySpace(v) ((v) * vec3(-1.0, 1.0, 1.0))

// PBS_TRANSPARENT: the unity shader uses "alpha" in its surface pragma
// for unity's PBS lighting that means premultiplied alpha: only the diffuse part fades, reflections and emission stay.
// call it after PBSApplyLighting
#ifdef PBS_TRANSPARENT
render_mode blend_premul_alpha;
#define PBSApplyAlpha(a) \
    ALBEDO = max(ALBEDO - pbsAmbientDiffuse * (1.0 - (a)), vec3(0.0)); \
    pbsDiffuseColor *= a; \
    ALPHA = mix(a, 1.0, pbsReflectivity)
#else
#define PBSApplyAlpha(a)
#endif

// unity's linear space unity_ColorSpaceDouble, used by detail albedo maps
const float UNITY_COLOR_SPACE_DOUBLE = 4.59479380;

// Reoriented Normal Mapping, takes [-1,1] normals (from unity's triplanar shaders)
vec3 BlendRNM(vec3 n1, vec3 n2)
{
    n1.z += 1.0;
    n2.xy = -n2.xy;
    return n1 * dot(n1, n2) / n1.z - n2;
}

float PBSPerceivedBrightness(vec3 c)
{
    return sqrt(0.299 * c.r * c.r + 0.587 * c.g * c.g + 0.114 * c.b * c.b);
}

// godot has no specular workflow, so unity's StandardSpecular inputs (diffuse color + specular color) are converted to
// metallic inputs, using the same conversion as KHR_materials_pbrSpecularGlossiness -> metallic/roughness.
// specularLevel is godot's SPECULAR, used to match dielectric reflectance below the default 4%
void SpecularToMetallic(vec3 diffuse, vec3 specular, out vec3 albedo, out float metallic, out float specularLevel)
{
    const float dielectric = 0.04;
    const float epsilon = 1e-4;

    float specularStrength = max(specular.r, max(specular.g, specular.b));
    float oneMinusSpecularStrength = 1.0 - specularStrength;
    float diffuseBrightness = PBSPerceivedBrightness(diffuse);
    float specularBrightness = PBSPerceivedBrightness(specular);

    metallic = 0.0;
    if (specularBrightness >= dielectric)
    {
        float b = diffuseBrightness * oneMinusSpecularStrength / (1.0 - dielectric) + specularBrightness - 2.0 * dielectric;
        float c = dielectric - specularBrightness;
        float d = max(b * b - 4.0 * dielectric * c, 0.0);
        metallic = clamp((-b + sqrt(d)) / (2.0 * dielectric), 0.0, 1.0);
    }

    vec3 fromDiffuse = diffuse * oneMinusSpecularStrength / (1.0 - dielectric) / max(1.0 - metallic, epsilon);
    vec3 fromSpecular = (specular - dielectric * (1.0 - metallic)) / max(metallic, epsilon);
    albedo = clamp(mix(fromDiffuse, fromSpecular, metallic * metallic), 0.0, 1.0);

    // godot dielectric f0 = 0.16 * SPECULAR^2, 0.5 = 4%
    specularLevel = metallic > 0.0 ? 0.5 : clamp(sqrt(specularStrength / 0.16), 0.0, 1.0);
}

struct PBSLighting
{
    vec3 albedo;
    float metallic;
    float roughness;
    float specular;
    vec3 specularColor;
    vec3 diffuseColor; // already reduced by the reflectivity
    vec3 ambientDiffuse; // the part of the final albedo that comes from diffuseColor
    float reflectivity; // unity's 1 - oneMinusReflectivity
};

// surface: metallic setup = (metallic, unused, unused, smoothness), specular setup (PBS_SPECULAR) = (specular rgb, smoothness)
PBSLighting PBSResolveLighting(vec3 albedo, vec4 surface)
{
    PBSLighting l;
    #ifdef PBS_SPECULAR
    SpecularToMetallic(albedo, surface.rgb, l.albedo, l.metallic, l.specular);
    l.specularColor = surface.rgb;
    l.reflectivity = max(surface.r, max(surface.g, surface.b));
    #else
    l.albedo = albedo;
    l.metallic = surface.r;
    l.specular = 0.5;
    l.specularColor = mix(vec3(0.04), albedo, l.metallic);
    l.reflectivity = mix(0.04, 1.0, l.metallic);
    #endif
    l.diffuseColor = albedo * (1.0 - l.reflectivity);
    l.roughness = 1.0 - surface.a;
    return l;
}

// specular setup regardless of PBS_SPECULAR, surface = (specular rgb, smoothness)
PBSLighting PBSResolveLightingSpecular(vec3 albedo, vec4 surface)
{
    PBSLighting l;
    SpecularToMetallic(albedo, surface.rgb, l.albedo, l.metallic, l.specular);
    l.specularColor = surface.rgb;
    l.reflectivity = max(surface.r, max(surface.g, surface.b));
    l.diffuseColor = albedo * (1.0 - l.reflectivity);
    l.roughness = 1.0 - surface.a;
    return l;
}

varying vec3 pbsSpecularColor;
varying vec3 pbsDiffuseColor;
varying float pbsReflectivity;

#include "res://Resources/ShaderIncs/GodotReflection.gdshaderinc"
#include "res://Resources/ShaderIncs/ResoniteProbes.gdshaderinc"

// the part of ALBEDO that comes from the diffuse color, for PBSApplyAlpha
varying vec3 pbsAmbientDiffuse;
varying vec3 pbsNormal; // the final normal, NORMAL is only for reflections (see PBSSplitNormal)

// Makes godot reflect this fraction (reflection) of the environment, while the ambient light is multiplied with l.diffuseColor
void PBSResolveReflection(inout PBSLighting l, float ndv, float occlusion, vec3 reflection)
{
    const vec3 average = vec3(1.0 / 3.0);
    float reflected, slope;
    float wanted = GodotReflectionF0(l.roughness, ndv, dot(reflection, average), reflected, slope);

    // the f0 metallic provides (albedo * metallic, with albedo * (1 - metallic) staying the same). less metallic if that's
    // too much already, and SPECULAR provides the rest
    float diffuse = max(dot(l.albedo, average) * (1.0 - l.metallic), 1e-5);
    l.metallic = min(l.metallic, wanted / (wanted + diffuse));
    float dielectric = max(wanted - diffuse * l.metallic / (1.0 - l.metallic), 0.0);
    // godot doesn't reflect less than metallic at grazing angles, even if f0 is black
    l.metallic = min(l.metallic, 50.0 * wanted);
    l.specular = sqrt(dielectric / (1.0 - l.metallic) / 0.16);

    float scale = max((1.0 - l.metallic) * occlusion + l.metallic * slope, 1e-3);
    l.ambientDiffuse = l.diffuseColor * occlusion / scale;
    l.albedo = max(l.ambientDiffuse + (reflection - reflected - (dielectric - wanted) * slope) / scale, vec3(0.0));
}

// Finds the ALBEDO, METALLIC and SPECULAR that make godot's ambient light the same as unity's (direct light doesn't use
// them, see light()). Two things are different:
// - reflections of the environment get much stronger at grazing angles in unity (FresnelLerp towards grazingTerm), and
//   occlusion applies to them too. see GodotReflection.gdshaderinc for godot
// - unity's diffuse and specular colors are independent. metallic and SPECULAR are picked to get the right amount of
//   reflection, and ALBEDO so that the sum of diffuse light and reflections has the right color
vec3 PBSReflection(PBSLighting l, float ndv, float occlusion)
{
    float smoothness = 1.0 - l.roughness;
    float grazing = clamp(smoothness + l.reflectivity, 0.0, 1.0);
    float a = l.roughness * l.roughness;
    #ifdef PBS_TOON_REFLECTION
    // ToonBRDF_Indirect
    return mix(l.specularColor, vec3(grazing), pow(1.0 - clamp(ndv, 0.0, 1.0), 4.0)) * occlusion;
    #else
    return mix(l.specularColor, vec3(grazing), pow(1.0 - clamp(ndv, 0.0, 1.0), 5.0)) / (a * a + 1.0) * occlusion;
    #endif
}
void PBSResolveAmbient(inout PBSLighting l, float ndv, float occlusion)
{
    PBSResolveReflection(l, ndv, occlusion, PBSReflection(l, ndv, occlusion));
}

// for screen space reflections (ScreenReflections.cs), only for materials that unity draws deferred
#if defined(PBS_LIT) && !defined(PBS_TRANSPARENT) && !defined(PROBES_PER_OBJECT)
#include "res://Resources/ShaderIncs/ResoniteSurfaceData.gdshaderinc"
#else
#define PBSReadSurface(l, ndv, occlusion)
#define PBSApplySurfaceData(l, occlusion)
#endif

// PBS_LIT: the shader is lit like unity's Standard, and sets its surface with PBSApplyLighting
#ifdef PBS_LIT
// godot would dim reflections where there's little ambient light
render_mode specular_occlusion_disabled;

// unity's BRDF1 with the actual diffuse and specular colors: metallic can't express a specular color that's tinted
// differently from the diffuse color, and SPECULAR is only meant for the environment (see PBSResolveAmbient)
void light()
{
    vec3 halfway = normalize(VIEW + LIGHT);
    float nl = max(dot(pbsNormal, LIGHT), 0.0);
    float nv = max(abs(dot(pbsNormal, VIEW)), 1e-4);
    float nh = clamp(dot(pbsNormal, halfway), 0.0, 1.0);
    float lh = clamp(dot(LIGHT, halfway), 0.0, 1.0);
    vec3 incoming = LIGHT_COLOR * ATTENUATION * nl;

    // unity's DisneyDiffuse. this is added to SPECULAR_LIGHT because godot multiplies DIFFUSE_LIGHT with ALBEDO, which only
    // approximates the diffuse color in the specular setup
    float grazing = 0.5 + 2.0 * lh * lh * ROUGHNESS - 1.0;
    float disney = (1.0 + grazing * pow(1.0 - nl, 5.0)) * (1.0 + grazing * pow(1.0 - min(nv, 1.0), 5.0));
    vec3 reflected = incoming / PI * disney * pbsDiffuseColor;

    float a = max(ROUGHNESS * ROUGHNESS, 0.002);
    float d = (nh * a * a - nh) * nh + 1.0;
    float distribution = a * a / (PI * (d * d + 1e-7)); // unity adds this too, it limits the brightness of very sharp highlights
    float visibility = 0.5 / max(nl * (nv * (1.0 - a) + a) + nv * (nl * (1.0 - a) + a), 1e-5);
    vec3 fresnel = pbsSpecularColor + (1.0 - pbsSpecularColor) * pow(1.0 - lh, 5.0);
    reflected += incoming * distribution * visibility * fresnel * SPECULAR_AMOUNT;

    #ifdef SURFACE_DATA
    if (renderite_surface_data) DIFFUSE_LIGHT += reflected / (1.0 - METALLIC);
    else
    #endif
    SPECULAR_LIGHT += reflected;
}

#endif

// the final normal in view space. normal maps have to be set before PBSApplyLighting.
// PBS_WRITES_NORMAL: the shader writes NORMAL instead of using a normal map
#if !defined(PBS_WRITES_NORMAL) && (defined(_NORMALMAP) || defined(_PACKED_NORMALMAP) || defined(PBS_USE_NORMAL_MAP))
#define PBSFinalNormal TangentToViewNormal(NORMAL_MAP * 2.0 - 1.0)
#define PBSResetNormalMap NORMAL_MAP = vec3(0.5, 0.5, 1.0);
#else
#define PBSFinalNormal NORMAL
#define PBSResetNormalMap
#endif

// back faces that keep their normal and steep bumps can face away from the viewer. unity still reflects the environment
// normally there (it uses abs(ndv)), but godot fades it out and loses its color. so NORMAL, which is used for reflections,
// always faces the viewer, while the actual normal is used for the ambient light (as the bent normal) and in light()
#define PBSSplitNormal \
    NORMAL = dot(pbsNormal, VIEW) < 0.0 ? -pbsNormal : pbsNormal; \
    PBSResetNormalMap \
    TANGENT = pbsNormal; \
    BENT_NORMAL_MAP = vec3(1.0, 0.5, 0.5);

// the shader has to set AO before PBSApplyLighting if this is enabled
#if defined(_OCCLUSION) || defined(PBS_USE_OCCLUSION)
#define PBSFinalOcclusion AO
#else
#define PBSFinalOcclusion 1.0
#endif

#define PBSApplyLighting(l) \
    l.metallic = min(l.metallic, 0.99); \
    pbsNormal = normalize(PBSFinalNormal); \
    PBSSplitNormal \
    PBSReadSurface(l, dot(NORMAL, VIEW), PBSFinalOcclusion) \
    PBSResolveAmbient(l, dot(NORMAL, VIEW), PBSFinalOcclusion); \
    pbsSpecularColor = l.specularColor; pbsDiffuseColor = l.diffuseColor; pbsReflectivity = l.reflectivity; \
    pbsAmbientDiffuse = l.ambientDiffuse; \
    ALBEDO = l.albedo; METALLIC = l.metallic; ROUGHNESS = l.roughness; SPECULAR = l.specular; \
    ApplyProbes(pbsNormal, pbsNormal) \
    PBSApplySurfaceData(l, PBSFinalOcclusion)

// godot flips the normals of back faces, unity only does if the shader asks for it. use this for unity shaders that don't
#define PBSKeepBackFaceNormal if (!FRONT_FACING) { NORMAL = -NORMAL; }

#endif
