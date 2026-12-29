using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Godot;

namespace Renderite.Godot.Source;

/// <summary>
/// Alternate versions of a mesh that stand in for unity geometry shaders, see MeshAsset.GetVariantMesh
/// </summary>
public enum MeshVariant
{
    Default,
    /// <summary>
    /// De-indexed triangles with per corner barycentrics (Wireframe)
    /// </summary>
    Barycentric,
    /// <summary>
    /// Points expanded to quads (BillboardUnlit)
    /// </summary>
    Billboard,
}

public enum ShaderVariant
{
    BlendModeMask = 0b00000000_00000000_00000000_00000111,
    
    BlendModeNone = 0,
    BlendModeOpaque,
    BlendModeCutout,
    BlendModeAlpha,
    BlendModeTransparent,
    BlendModeAdditive,
    BlendModeMultiply,
    
    CullModeMask  = 0b00000000_00000000_00000000_00011000,
    
    CullModeFront = 0b00000000_00000000_00000000_00001000,
    CullModeBack  = 0b00000000_00000000_00000000_00010000,
    CullModeOff   = 0b00000000_00000000_00000000_00011000,
    
    ZTestMask = 0b00000000_00000000_00000000_01100000,
    ZTestDefault = 0,
    ZTestInvert = 0b00000000_00000000_00000000_00100000,
    ZTestDisable = 0b00000000_00000000_00000000_01000000,
    
    ZWriteMask = 0b00000000_00000000_00000001_10000000,
    ZWriteOn = 0b00000000_00000000_00000000_10000000,
    ZWriteOff = 0b00000000_00000000_00000001_00000000,

    //stencil, already converted to godot's model (see MaterialInstance.UpdateStencil)
    //comparison: 0 = stencil disabled, otherwise StencilCompare + 1
    StencilCompareMask  = 0b00000000_00000000_00001110_00000000,
    StencilWrite        = 0b00000000_00000000_00010000_00000000,
    StencilRefMask      = 0b00000000_00011111_11100000_00000000,
    StencilMask = StencilCompareMask | StencilWrite | StencilRefMask,

    //ColorMask 0, used by stencil writers that shouldn't be visible
    ColorMaskNone       = 0b00000000_00100000_00000000_00000000,

    //the material has an _OffsetFactor or _OffsetUnits, see ResoniteDepthOffset.gdshaderinc
    DepthOffset         = 0b00000000_01000000_00000000_00000000,

    //draws particles, see ParticleShader
    ParticlesMask       = 0b00000001_10000000_00000000_00000000,
    ParticleBillboards  = 0b00000000_10000000_00000000_00000000,
    ParticleMeshes      = 0b00000001_00000000_00000000_00000000,
    ParticleTrails      = 0b00000001_10000000_00000000_00000000,

    //opaque, but unity draws it after gaussian splats, see SplatMarks
    SplatMark           = 0b00000010_00000000_00000000_00000000,

    //the version for skyboxes, see SkyboxManager. all others are ignored with it
    Sky                 = 0b00000100_00000000_00000000_00000000,
}

public static class ShaderVariantBits
{
    public const int StencilCompareShift = 9;
    public const int StencilRefShift = 13;
    public const int ParticlesShift = 23;
}

/// <summary>
/// Godot's stencil comparisons (the compare_* keywords of stencil_mode)
/// </summary>
public enum StencilCompare
{
    Always,
    Less,
    Equal,
    LessOrEqual,
    Greater,
    NotEqual,
    GreaterOrEqual,
}
public class ShaderInstance
{
    private class InternalShader
    {
        public Rid Rid => Shader.GetRid();
        public readonly Shader Shader = new();
    }
    //they're kept even when no material uses them anymore. while a world loads the same ones are needed again and again, and
    //making one takes several milliseconds
    private readonly Dictionary<ShaderVariant, InternalShader> _shaderMap = new();
    static ShaderInstance() => GlobalLighting.Initialize();
    /// <summary>
    /// When a shader was compiled the last time, in milliseconds since the start. While a world loads that goes on for seconds
    /// </summary>
    public static ulong LastCompiled { get; private set; }

    /// <summary>
    /// Unity source file name followed by the enabled keywords
    /// </summary>
    public string Name;
    public string BaseShader
    {
        get;
        set
        {
            field = value;
            _colorUniforms = null;
            _particleShader = null;
            IsSky = value?.Contains("shader_type sky") ?? false;
            CanMarkSplats = value is not null && !AlwaysTransparent.IsMatch(value);
            CanMarkSplatsAsCutout = CanMarkSplats && (!value.Contains("SetAlpha(") || value.Contains("SetAlphaCutout("));
            UsesZWrite = value is null || !value.Contains("ResoniteBlendMode") || value.Contains("ResoniteZWriteMode");
            ParsePasses();
        }
    }

    /// <summary>
    /// Unity shaders with several passes that only differ by a value (FurFX's shells) are ported as one shader that declares
    /// the passes with a line "// RENDERITE_PASSES uniformName value0 value1 ...". MaterialInstance renders those with one
    /// godot material per pass (chained with next_pass), each with the uniform set to its pass' value
    /// </summary>
    public string PassUniform { get; private set; }
    public float[] PassValues { get; private set; } = [];

    /// <summary>
    /// Names of the uniforms declared as source_color, see MaterialInstance.ConvertColor
    /// </summary>
    public HashSet<StringName> ColorUniforms
    {
        get
        {
            if (_colorUniforms is not null) return _colorUniforms;
            if (BaseShader is null) return [];
            //parsed separately from the variants, which don't differ in uniforms. godot reports source_color vectors as colors
            var shader = new Shader { Code = BaseShader };
            var parameters = RenderingServer.GetShaderParameterList(shader.GetRid());
            UsesProbes = parameters.Any(i => i["name"].AsString() == ReflectionProbes.CountParameter);
            ProbesPerObject = parameters.Any(i => i["name"].AsString() == ReflectionProbes.PerObjectParameter);
            LastCompiled = Time.GetTicksMsec();
            _colorUniforms = parameters
                .Where(i => i["type"].AsInt32() == (int)global::Godot.Variant.Type.Color).Select(i => i["name"].AsStringName()).ToHashSet();
            return _colorUniforms;
        }
    }
    private HashSet<StringName> _colorUniforms;
    /// <summary>
    /// Whether it's lit by reflection probes (ResoniteProbes.gdshaderinc). Known after ColorUniforms has been read
    /// </summary>
    public bool UsesProbes { get; private set; }
    /// <summary>
    /// Whether unity never uses deferred rendering for it, see ReflectionProbes
    /// </summary>
    public bool ProbesPerObject { get; private set; }

    /// <summary>
    /// False for shaders that godot always draws as transparent. The ones where it depends are handled in ResoniteSplatMark.gdshaderinc
    /// </summary>
    public bool CanMarkSplats { get; private set; }
    /// <summary>
    /// The same with the blend mode for cutouts, which some shaders draw as transparent
    /// </summary>
    public bool CanMarkSplatsAsCutout { get; private set; }
    /// <summary>
    /// False for shaders with blend modes that ignore ShaderVariant.ZWriteOff, like Unlit
    /// </summary>
    public bool UsesZWrite { get; private set; }
    private static readonly Regex AlwaysTransparent =
        new(@"\bALPHA\s*=|hint_(screen|depth)_texture|render_mode[^;]*\b(depth_draw_never|depth_test_disabled|blend_(add|sub|mul|premul_alpha))\b");

    /// <summary>
    /// Whether it's already a sky shader
    /// </summary>
    public bool IsSky { get; private set; }
    /// <summary>
    /// The same shader written for skyboxes, or null
    /// </summary>
    private string SkyPath => $"res://Resources/SkyShaders/{Name?.Split(' ')[0]}.gdshader";
    public bool HasSkyVersion => BaseShader is not null && !IsSky && (_hasSkyVersion ??= ResourceLoader.Exists(SkyPath));
    private bool? _hasSkyVersion;
    private string GetSkyCode() =>
        string.Concat(BaseShader.Split('\n').TakeWhile(i => i.StartsWith("#define ")).Select(i => i + "\n")) + ResourceLoader.Load<Shader>(SkyPath).Code;

    private const string PassesDirective = "// RENDERITE_PASSES ";

    private void ParsePasses()
    {
        PassUniform = null;
        PassValues = [];
        if (BaseShader is null) return;
        //only at the start of a line, since comments also mention it
        var index = BaseShader.StartsWith(PassesDirective, StringComparison.Ordinal) ? 0 : BaseShader.IndexOf("\n" + PassesDirective, StringComparison.Ordinal) + 1;
        if (index == 0 && !BaseShader.StartsWith(PassesDirective, StringComparison.Ordinal)) return;
        var start = index + PassesDirective.Length;
        var end = BaseShader.IndexOf('\n', start);
        var tokens = BaseShader[start..(end < 0 ? BaseShader.Length : end)].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2) return;
        PassUniform = tokens[0];
        PassValues = tokens.Skip(1).Select(i => float.Parse(i, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    }

    /// <summary>
    /// Shaders that unity implements with a geometry shader, and the mesh variant (MeshAsset.GetVariantMesh) that stands in
    /// for it. Matched against the shader name sent in ShaderUpload
    /// </summary>
    public static readonly Dictionary<string, MeshVariant> MeshVariants = new()
    {
        ["Wireframe"] = MeshVariant.Barycentric,
        ["WireframeDoubleSided"] = MeshVariant.Barycentric,
        ["WireframeUnlitTransition"] = MeshVariant.Barycentric,
        ["BillboardUnlit"] = MeshVariant.Billboard,
        ["XSToon2.0_WireframeOverride"] = MeshVariant.Barycentric,
        ["XSToon2.0_WireframeOverride_A2C"] = MeshVariant.Barycentric,
    };
    public MeshVariant MeshVariant;
    /// <summary>
    /// Whether it changes what's behind it on the screen (unity's GrabPass), see ResoniteFilter.gdshaderinc
    /// </summary>
    public bool IsFilter;
    /// <summary>
    /// Whether unity's version has a ShadowCaster pass. Unlit ones usually don't, but godot gives everything a shadow
    /// </summary>
    public bool CastsShadows = true;
    private static readonly HashSet<string> UnlitWithShadow = ["CADShader", "Overlay", "TestShader"];
    private static readonly HashSet<string> LitWithoutShadow = ["Depth_Shader_PlayerFinder_1", "FogBoxVolume"];
    public static bool GetCastsShadows(string name, string code) =>
        UnlitWithShadow.Contains(name) || !LitWithoutShadow.Contains(name) && !System.Text.RegularExpressions.Regex.IsMatch(code, @"render_mode[^;]*\bunshaded\b");

    private string _particleShader;

    //the shaders for particles are made on the main thread, all others on the one for materials
    public Rid GetShader(ShaderVariant variant)
    {
        InternalShader value;
        lock (_shaderMap)
            if (_shaderMap.TryGetValue(variant, out value))
                return value.Rid;
        value = CreateShader(variant);
        lock (_shaderMap)
        {
            if (!_shaderMap.TryAdd(variant, value)) value = _shaderMap[variant];
            return value.Rid;
        }
    }
    private InternalShader CreateShader(ShaderVariant variant)
    {
        var value = new InternalShader();
        if (variant == 0) value.Shader.Code = BaseShader;
        else if ((variant & ShaderVariant.Sky) != 0) value.Shader.Code = GetSkyCode();
        else
        {
            var code = new StringBuilder();
            
            //blend mode variant
            var blend = variant & ShaderVariant.BlendModeMask;
            if (blend > 0) code.Append($"#define BLEND_MODE {((int)blend) - 1}\n");

            //cull mode variant
            var cull = variant & ShaderVariant.CullModeMask;
            if (cull > 0)
            {
                switch (cull)
                {
                    case ShaderVariant.CullModeOff:
                        code.Append("#define CULL_MODE 0\n");
                        break;
                    case ShaderVariant.CullModeFront:
                        code.Append("#define CULL_MODE 1\n");
                        break;
                    case ShaderVariant.CullModeBack:
                        code.Append("#define CULL_MODE 2\n");
                        break;
                }
            }

            //depth test variant
            var depth = variant & ShaderVariant.ZTestMask;
            if (depth > 0) code.Append(depth is ShaderVariant.ZTestInvert ? "#define ZTEST_MODE 1\n" : "#define ZTEST_MODE 2\n");

            var zwrite = variant & ShaderVariant.ZWriteMask;
            if (zwrite > 0) code.Append(zwrite is ShaderVariant.ZWriteOn ? "#define ZWRITE_MODE 0\n" : "#define ZWRITE_MODE 1\n");

            //stencil variant, consumed by ResoniteStencil.gdshaderinc
            var compare = ((int)(variant & ShaderVariant.StencilCompareMask)) >> ShaderVariantBits.StencilCompareShift;
            if (compare > 0)
            {
                var compareKeyword = (StencilCompare)(compare - 1) switch
                {
                    StencilCompare.Less => "compare_less",
                    StencilCompare.Equal => "compare_equal",
                    StencilCompare.LessOrEqual => "compare_less_or_equal",
                    StencilCompare.Greater => "compare_greater",
                    StencilCompare.NotEqual => "compare_not_equal",
                    StencilCompare.GreaterOrEqual => "compare_greater_or_equal",
                    _ => "compare_always",
                };
                var write = (variant & ShaderVariant.StencilWrite) != 0;
                var read = compareKeyword != "compare_always";
                var reference = ((int)(variant & ShaderVariant.StencilRefMask)) >> ShaderVariantBits.StencilRefShift;
                var flags = (read, write) switch
                {
                    (true, true) => "read, write",
                    (false, true) => "write",
                    _ => "read",
                };
                code.Append($"#define STENCIL_MODE_ARGS {flags}, {compareKeyword}, {reference}\n");
                if (read) code.Append("#define STENCIL_READ\n");
            }

            if ((variant & ShaderVariant.ColorMaskNone) != 0) code.Append("#define COLOR_MASK_NONE\n");

            if ((variant & ShaderVariant.DepthOffset) != 0) code.Append("#define DEPTH_OFFSET\n");

            var particles = (int)(variant & ShaderVariant.ParticlesMask) >> ShaderVariantBits.ParticlesShift;
            if (particles > 0) code.Append($"#define RENDERITE_PARTICLES {particles}\n");
            if (particles > 0 && (variant & ShaderVariant.ParticlesMask) is not ShaderVariant.ParticleMeshes) code.Append("#define RENDERITE_PARTICLES_ONLY_UV\n");

            code.Append(particles > 0 ? _particleShader ??= ParticleShader.Convert(BaseShader) : BaseShader);
            if ((variant & ShaderVariant.SplatMark) != 0)
                code.Append($"\n#define SPLAT_MARK {Splats.SplatMarks.Value}\n#include \"res://Resources/ShaderIncs/ResoniteSplatMark.gdshaderinc\"\n");
            value.Shader.Code = code.ToString();
            LastCompiled = Time.GetTicksMsec();
        }
        return value;
    }
}
