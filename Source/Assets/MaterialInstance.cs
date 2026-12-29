using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Renderite.Godot.Source.Splats;
using Renderite.Shared;

namespace Renderite.Godot.Source;

public class MaterialInstance
{
    public Rid MaterialRid = RenderingServer.MaterialCreate();
    
    public MaterialRenderType Type
    {
        get;
        set
        {
            field = value;
            UpdateBlendMode();
        }
    } = MaterialRenderType.Opaque;
    public float SourceBlendProp
    {
        get;
        set
        {
            field = value;
            UpdateBlendMode();
        }
    }
    public float DestinationBlendProp
    {
        get;
        set
        {
            field = value;
            UpdateBlendMode();
        }
    }
    public bool UseBlendMode;

    /// <summary>
    /// As sent by the host, RenderPriority is what's left of it in godot
    /// </summary>
    public int RenderQueue
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateDefaultProbes();
            if (value > 2500) SplatMarks.Register(this);
            UpdateSplatMark();
            UpdatePassPriorities();
            ShaderChanged?.Invoke(this);
        }
    } = -1;
    /// <summary>
    /// Set when a renderer with a sorting order uses this. unity sorts by that first, but godot by priority, so there
    /// can't be one. MeshInstance uses the queue to sort the layers of a mesh instead
    /// </summary>
    public bool IgnorePriority
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdatePassPriorities();
        }
    }
    public int RenderPriority
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdatePassPriorities();
        }
    }
    /// <summary>
    /// The priority of the first pass. Godot draws opaque and transparent materials separately, but unity only goes by the queue: in the
    /// transparent list the ones with an opaque queue have to come before all others
    /// </summary>
    public int BasePriority => IgnorePriority ? 0
        : IsDrawnOpaque ? RenderPriority
        : RenderQueue is >= 0 and <= 2500 ? Mathf.Clamp(RenderQueue - 2000, -8, 39) - 120
        : Mathf.Max(RenderPriority, -80);

    private static int _created;
    /// <summary>
    /// Increases with every new material, see DrawOrder
    /// </summary>
    private readonly int _creationOrder = System.Threading.Interlocked.Increment(ref _created);
    /// <summary>
    /// Sorts the materials of a renderer like unity does. Above queue 2500 they're drawn in the order they're assigned. Below that,
    /// unity goes by its instance ids instead, which decrease: the material that was made first is drawn last, so it's on top where
    /// others are in the same place. What's drawn with deferred rendering comes before the rest
    /// </summary>
    public (int, int, int, int) DrawOrder(int index) => RenderQueue is < 0 or > 2500
        ? (1, 1, RenderQueue < 0 ? 3000 : RenderQueue, index)
        : (0, UsesProbes && !ProbesPerObject ? 0 : 1, RenderQueue, -_creationOrder);

    private void UpdateBlendMode()
    {
        //format: MaterialRenderType, SrcBlendProp, DstBlendProp
        //Opaque = Opaque, 1, 0
        //Cutout = TransparentCutout, 1, 0
        //Alpha = Transparent, 5, 10
        //Transparent = Transparent, 1, 10
        //Additive = Transparent, 1, 1
        //Multiply = Transparent, 2, 0
        if (!UseBlendMode) return;
        //for some reason, resonite still uses unity's frankly shit blending system, so we have to convert it here
        ShaderVariant variant;
        switch (Type)
        {
            //unity blends with whatever factors are set, the render type doesn't matter for that
            case MaterialRenderType.Opaque when Mathf.IsZeroApprox(DestinationBlendProp) && !Mathf.IsEqualApprox(SourceBlendProp, 2):
                variant = ShaderVariant.BlendModeOpaque;
                break;
            case MaterialRenderType.TransparentCutout:
                variant = ShaderVariant.BlendModeCutout;
                break;
            case MaterialRenderType.Transparent:
            default:
            {
                if (Mathf.IsEqualApprox(SourceBlendProp, 1))
                    variant = DestinationBlendProp switch
                    {
                        0 => ShaderVariant.BlendModeOpaque,
                        10 => ShaderVariant.BlendModeTransparent,
                        _ => ShaderVariant.BlendModeAdditive,
                    };
                else if (Mathf.IsEqualApprox(SourceBlendProp, 5))
                    variant = ShaderVariant.BlendModeAlpha;
                else
                    variant = ShaderVariant.BlendModeMultiply;
                break;
            }
        }
        if ((Variant & ShaderVariant.BlendModeMask) == variant) return;
        //GD.Print($"Changing blend mode: {variant}");
        ChangeBaseShader(variant, ShaderVariant.BlendModeMask);
    }

    //unity stencil state, see UpdateStencil
    public int StencilRef
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateStencil();
        }
    }
    public int StencilComp
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateStencil();
        }
    } = 8; //Always
    public int StencilOp
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateStencil();
        }
    }
    public int StencilReadMask
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateStencil();
        }
    } = 255;
    public int StencilWriteMask
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateStencil();
        }
    } = 255;
    public int ColorMask
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            ChangeBaseShader(value == 0 ? ShaderVariant.ColorMaskNone : 0, ShaderVariant.ColorMaskNone);
        }
    } = 15;

    /// <summary>
    /// Converts unity's stencil state to godot's stencil_mode. Godot's stencil_mode only supports a single reference value
    /// that's used for both comparison and writing, always replaces on write, and has no read/write masks, so:
    /// - Keep doesn't write, Replace writes the reference
    /// - Increment/Decrement write ref +/- 1. If compared with Equal (the usual "push/pop mask" pattern), the comparison is
    ///   shifted so it still passes where the buffer equals the original ref (it also passes for values beyond it)
    /// - Zero writes 0. The comparison is against 0 too, so Equal becomes "anything but 0". Invert is ignored
    /// - Read/write masks are ignored, except for resonite's nested UI masks (ConvertNestedMask)
    /// </summary>
    private void UpdateStencil()
    {
        //unity CompareFunction: 0 Disabled, 1 Never, 2 Less, 3 Equal, 4 LessEqual, 5 Greater, 6 NotEqual, 7 GreaterEqual, 8 Always
        //unity StencilOp: 0 Keep, 1 Zero, 2 Replace, 3 IncrSat, 4 DecrSat, 5 Invert, 6 IncrWrap, 7 DecrWrap
        var reference = Mathf.Clamp(StencilRef, 0, 255);
        StencilCompare? compare = StencilComp switch
        {
            2 => StencilCompare.Less,
            3 => StencilCompare.Equal,
            4 => StencilCompare.LessOrEqual,
            5 => StencilCompare.Greater,
            6 => StencilCompare.NotEqual,
            7 => StencilCompare.GreaterOrEqual,
            8 => StencilCompare.Always,
            _ => null, //disabled, never isn't supported
        };
        var write = false;
        if (compare.HasValue)
        {
            switch (StencilOp)
            {
                case 1:
                    write = true;
                    if (compare == StencilCompare.Equal && reference != 0) compare = StencilCompare.NotEqual;
                    reference = 0;
                    break;
                case 2:
                    write = true;
                    break;
                case 3:
                case 6:
                    write = true;
                    if (compare == StencilCompare.Equal) compare = StencilCompare.Greater; //ref + 1 > buffer, buffer <= ref
                    reference = StencilOp == 3 ? Mathf.Min(reference + 1, 255) : (reference + 1) & 255;
                    break;
                case 4:
                case 7:
                    write = true;
                    if (compare == StencilCompare.Equal) compare = StencilCompare.Less; //ref - 1 < buffer, buffer >= ref
                    reference = StencilOp == 4 ? Mathf.Max(reference - 1, 0) : (reference - 1) & 255;
                    break;
            }
            //always without a write does nothing
            if (compare == StencilCompare.Always && !write) compare = null;
        }

        var mask = default(NestedMask);
        if (ConvertNestedMask() is { } nested) (compare, write, reference, mask) = nested;

        ShaderVariant variant = 0;
        if (compare.HasValue)
        {
            variant |= (ShaderVariant)(((int)compare.Value + 1) << ShaderVariantBits.StencilCompareShift);
            variant |= (ShaderVariant)(reference << ShaderVariantBits.StencilRefShift);
            if (write) variant |= ShaderVariant.StencilWrite;
        }
        var maskChanged = Mask != mask;
        Mask = mask;
        ChangeBaseShader(variant, ShaderVariant.StencilMask);
        if (maskChanged) ShaderChanged?.Invoke(this);
    }

    /// <param name="Level">0 if the material isn't part of a nested UI mask, 1 for the outermost</param>
    /// <param name="Type">What it does with the mask</param>
    public readonly record struct NestedMask(int Level, NestedMaskType Type);
    public enum NestedMaskType
    {
        Content,
        Start,
        End,
    }
    /// <summary>
    /// See ConvertNestedMask
    /// </summary>
    public NestedMask Mask { get; private set; }

    /// <summary>
    /// Masks in resonite's UI can contain others. Each level has its own stencil bit, so level n has the reference 2^n - 1:
    /// - a mask replaces it where the outer level is (read mask without its own bit)
    /// - what's inside is drawn where all bits are set
    /// - afterwards the mask's own bit is removed again
    ///
    /// Godot has no read/write masks, so level n is 256 - n in the buffer instead, and 0 is still outside of everything. That way
    /// "outer level, but not outside" is a single comparison (code &lt;= buffer).
    /// Removing an inner mask isn't possible like that, since it would also add the outer one outside of it. Instead MeshInstance
    /// draws the outer masks again at that point
    /// </summary>
    /// <returns>null if this isn't such a mask</returns>
    private (StencilCompare? compare, bool write, int reference, NestedMask mask)? ConvertNestedMask()
    {
        if (StencilRef is not (1 or 3 or 7 or 15 or 31 or 63 or 127)) return null;
        var outer = StencilRef >> 1;
        var outermost = outer == 0;
        var level = System.Numerics.BitOperations.PopCount((uint)StencilRef);
        var code = 256 - level;
        var start = new NestedMask(level, NestedMaskType.Start);
        var content = new NestedMask(level, NestedMaskType.Content);
        var end = new NestedMask(level, NestedMaskType.End);
        return (StencilComp, StencilOp) switch
        {
            (8, 2) when outermost && StencilWriteMask == 1 => (StencilCompare.Always, true, code, start),
            (3, 2) when StencilReadMask == outer && StencilWriteMask == StencilRef =>
                (outermost ? StencilCompare.Always : StencilCompare.LessOrEqual, true, code, start),
            (3, 0) when StencilReadMask == StencilRef => outermost ? (StencilCompare.NotEqual, false, 0, content) : (StencilCompare.Equal, false, code, content),
            (3, 1) when StencilReadMask == StencilRef && StencilWriteMask == StencilRef - outer =>
                outermost ? (StencilCompare.Always, true, 0, end) : (null, false, 0, end),
            _ => null,
        };
    }

    /// <summary>
    /// _OffsetFactor and _OffsetUnits, null leaves a value as it is
    /// </summary>
    public void UpdateDepthOffset(float? factor, float? units)
    {
        _offsetFactor = factor ?? _offsetFactor;
        _offsetUnits = units ?? _offsetUnits;
        ChangeBaseShader(_offsetFactor != 0 || _offsetUnits != 0 ? ShaderVariant.DepthOffset : 0, ShaderVariant.DepthOffset);
    }
    private float _offsetFactor;
    private float _offsetUnits;

    public void SetValue(StringName name, Variant value) => SetParam(name, value);

    /// <summary>
    /// Sets a shader parameter on every pass, and remembers it for passes created later
    /// </summary>
    private void SetParam(StringName name, Variant value)
    {
        var converted = ConvertColor(name, value);
        lock (_lock)
        {
            _params[name] = value;
            foreach (var copy in _copies)
            {
                if (copy.Block?.Values.ContainsKey(name) ?? false) continue;
                foreach (var material in copy.Passes) RenderingServer.MaterialSetParam(material, name, converted);
            }
        }
    }

    /// <summary>
    /// The host sends colors sRGB encoded. unity decodes them when the shader declares the property as Color, ports mark those
    /// uniforms as source_color. godot only does the same for Color values, vectors are always passed as they are
    /// </summary>
    private Variant ConvertColor(StringName name, Variant value)
    {
        if (value.VariantType is not global::Godot.Variant.Type.Vector4 || !(Shader?.ColorUniforms.Contains(name) ?? false)) return value;
        var v = value.AsVector4();
        return new Color(v.X, v.Y, v.Z, v.W);
    }
    /// <summary>
    /// The shader parameters that make up a texture property
    /// </summary>
    public static IEnumerable<(StringName name, Variant value)> TextureParameters(int id, TextureEntry entry)
    {
        var name = MaterialManager.PropertyIdMap[id].ToString();
        var rid = entry?.Rid ?? new Rid();
        yield return ($"{name}_Nearest", rid);
        yield return ($"{name}_Linear", rid); //cubemaps and volumes
        yield return ($"{name}_Clamped", rid);
        yield return ($"{name}_Anisotropic", rid);
        foreach (var parameter in FlagsParameters(id, entry)) yield return parameter;
    }
    /// <summary>
    /// The parameters that can change while a texture is used
    /// </summary>
    public static IEnumerable<(StringName name, Variant value)> FlagsParameters(int id, TextureEntry entry)
    {
        if (entry is RenderTextureEntry { RightEye: { } right }) yield return ($"{MaterialManager.PropertyIdMap[id]}_RightEye", right.Rid);
        yield return (FlagsParameter(id), entry is not null ? (int)entry.Flags : default(Variant)); //without a texture it's the shader's default
    }
    public static StringName FlagsParameter(int id) => $"{MaterialManager.PropertyIdMap[id]}_Flags";

    public void SetTexture(int id, TextureEntry entry)
    {
        foreach (var (name, value) in TextureParameters(id, entry)) SetParam(name, value);

        if (_textureCache.TryGetValue(id, out var existing) && existing is not null) existing.FlagsChanged -= EntryOnFlagsChanged;
        _textureCache[id] = entry;
        if (entry is not null) entry.FlagsChanged += EntryOnFlagsChanged;
    }
    private void EntryOnFlagsChanged(TextureEntry obj)
    {
        foreach (var id in _textureCache.Where(i => i.Value == obj).Select(i => i.Key))
            foreach (var (name, value) in FlagsParameters(id, obj)) SetParam(name, value);
    }

    public ShaderInstance Shader
    {
        get;
        set
        {
            if (field == value) return;
            lock (_variantLock)
            {
                field = value;
                UseBlendMode = false;
                Variant = WithSplatMark(Variant);
                if (!_updating) ApplyShader();
            }
            UpdatePassPriorities();
            //the new shader can declare different properties as colors
            _ = field?.ColorUniforms;
            if (UsesProbes) UsingProbes[this] = true;
            else UsingProbes.TryRemove(this, out _);
            lock (_lock)
                foreach (var copy in _copies)
                foreach (var material in copy.Passes)
                    ApplyParams(copy, material);
            UpdatePasses();
            //_paramCache.Clear();
            foreach (var entry in _textureCache.Where(i => i.Value is not null)) entry.Value.FlagsChanged -= EntryOnFlagsChanged;
            _textureCache.Clear();
            ShaderChanged?.Invoke(this);
        }
    }
    /// <summary>
    /// Raised when the shader, whether it writes depth or is drawn as opaque or the render queue changes, so mesh renderers can switch meshes if MeshVariant changed and sort
    /// their layers again
    /// </summary>
    public event Action<MaterialInstance> ShaderChanged;
    public MeshVariant MeshVariant => Shader?.MeshVariant ?? MeshVariant.Default;

    /// <summary>
    /// What a filter reads instead of the screen, see FilterBackdrop. An empty rid goes back to the screen
    /// </summary>
    public void SetBackdrop(Rid texture)
    {
        if (_backdrop == texture) return;
        _backdrop = texture;
        SetParam("_FilterBackdrop", texture);
        SetParam("_HasFilterBackdrop", texture != new Rid());
    }
    private Rid _backdrop;
    public bool Instantiated;
    
    public ShaderVariant Variant;

    //public Dictionary<int, Variant> _paramCache = new();
    public Dictionary<int, TextureEntry> _textureCache = new();

    /*
    private Rid _currentShader;
    private void ChangeShader(Rid shaderRid)
    {
        if (MaterialRid == new Rid()) return;
        if (shaderRid == new Rid() || _currentShader == new Rid())
        {
            RenderingServer.MaterialSetShader(MaterialRid, shaderRid);
            _currentShader = shaderRid;
            return;
        }
        var list = RenderingServer.GetShaderParameterList(_currentShader).Select(i => i["name"].AsStringName()).Select(i => (i, RenderingServer.MaterialGetParam(MaterialRid, i))).ToArray();
        RenderingServer.MaterialSetShader(MaterialRid, shaderRid);
        foreach (var param in list) RenderingServer.MaterialSetParam(MaterialRid, param.Item1, param.Item2);
        _currentShader = shaderRid;
    }
    */

    public void ChangeBaseShader(ShaderVariant value, ShaderVariant mask)
    {
        bool changesDepth, changesList;
        lock (_variantLock)
        {
            var oldVariant = Variant;
            var newVariant = WithSplatMark((Variant & (~mask)) | (value & mask));
            if (oldVariant == newVariant) return;
            //GD.Print($"Changing shader variant. Old: {oldVariant:X} New: {newVariant:X}");
            Variant = newVariant;
            if (Shader is null) return;
            if (!_updating) ApplyShader();
            changesDepth = ((oldVariant ^ newVariant) & ShaderVariant.ZWriteMask) != 0;
            changesList = IsOpaque(oldVariant) != IsOpaque(newVariant);
        }
        if (changesList) UpdatePassPriorities();
        if (changesDepth || changesList) ShaderChanged?.Invoke(this);
    }
    //never on the main thread, because whoever holds it can wait for that
    private readonly object _variantLock = new();

    /// <summary>
    /// The host sends the shader, blend mode, culling etc. one after the other. Between this and EndUpdate they're only collected,
    /// so that only the shader for all of them is made, not one after every change. Not on the main thread
    /// </summary>
    public void BeginUpdate()
    {
        lock (_variantLock) _updating = true;
    }
    public void EndUpdate()
    {
        lock (_variantLock)
        {
            _updating = false;
            ApplyShader();
        }
    }
    private bool _updating;
    /// <summary>
    /// Makes the materials use the shader for the current Variant. Only while holding _variantLock
    /// </summary>
    private void ApplyShader()
    {
        var next = (Shader, Variant);
        if (next != _applied && (Shader ?? _applied.shader) is not null)
        {
            SetShaderRid(Shader?.GetShader(Variant) ?? new Rid());
            lock (_particleShaders) _applied = next;
            UpdateParticleShaders();
        }
        UpdateInvisibleShader();
    }
    /// <summary>
    /// What the materials use, Shader and Variant can be ahead of it (see BeginUpdate). Changed while holding _particleShaders, since
    /// the main thread reads it for particles
    /// </summary>
    private (ShaderInstance shader, ShaderVariant variant) _applied;

    /// <summary>
    /// Has to be called after SplatMarks.Enabled changed, not on the main thread
    /// </summary>
    public void UpdateSplatMark() => ChangeBaseShader(0, 0);
    /// <summary>
    /// Whether godot draws this with the opaque objects. False if unsure
    /// </summary>
    public bool IsDrawnOpaque => IsOpaque(Variant);
    private bool IsOpaque(ShaderVariant variant) => (variant & ShaderVariant.BlendModeMask) switch
    {
        0 or ShaderVariant.BlendModeOpaque => Shader?.CanMarkSplats ?? false,
        ShaderVariant.BlendModeCutout => Shader?.CanMarkSplatsAsCutout ?? false,
        _ => false,
    } && (variant & (ShaderVariant.StencilCompareMask | ShaderVariant.ColorMaskNone | ShaderVariant.ZTestMask)) == 0 && ((variant & ShaderVariant.ZWriteMask) != ShaderVariant.ZWriteOff || Shader is { UsesZWrite: false });
    private ShaderVariant WithSplatMark(ShaderVariant variant)
    {
        //only what godot draws as opaque. a mask of its own is more important
        var marked = SplatMarks.Enabled && RenderQueue > 2500 && IsOpaque(variant) && (variant & ShaderVariant.StencilMask) == 0 && (variant & ShaderVariant.ZWriteMask) != ShaderVariant.ZWriteOff;
        return marked ? variant | ShaderVariant.SplatMark : variant & ~ShaderVariant.SplatMark;
    }

    /// <summary>
    /// The shader of invisible copies (see Acquire), only for materials that start a mask. It's prepared here because shaders
    /// aren't made on the main thread
    /// </summary>
    private void UpdateInvisibleShader()
    {
        var shader = Mask.Type is NestedMaskType.Start ? Shader : null;
        var variant = Variant | ShaderVariant.ColorMaskNone;
        if (shader == _invisibleShader && (shader is null || variant == _invisibleVariant)) return;
        (_invisibleShader, _invisibleVariant) = (shader, variant);
        var rid = shader?.GetShader(variant) ?? new Rid();
        lock (_lock)
        {
            _invisibleShaderRid = rid;
            foreach (var material in _copies.Where(i => i.Invisible).SelectMany(i => i.Passes)) RenderingServer.MaterialSetShader(material, rid);
        }
    }
    private ShaderInstance _invisibleShader;
    private ShaderVariant _invisibleVariant;
    private Rid _invisibleShaderRid;

    /// <summary>
    /// The shaders of copies for particles (see AcquireParticles) and the sky, by one of ShaderVariant.Particle* or Sky
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ShaderVariant, (ShaderInstance shader, ShaderVariant variant, Rid rid)> _particleShaders = new();
    private void UpdateParticleShaders()
    {
        lock (_particleShaders)
            foreach (var kind in _particleShaders.Keys.ToArray()) UpdateParticleShader(kind);
    }
    private void UpdateParticleShader(ShaderVariant kind)
    {
        var (shader, variant) = kind is ShaderVariant.Sky ? (_applied.shader is { HasSkyVersion: true } ? _applied.shader : null, kind) : (_applied.shader, _applied.variant | kind);
        var old = _particleShaders.GetValueOrDefault(kind);
        if (shader == old.shader && (shader is null || variant == old.variant)) return;
        var rid = shader?.GetShader(variant) ?? new Rid();
        lock (_lock)
        {
            _particleShaders[kind] = (shader, variant, rid);
            foreach (var material in _copies.Where(i => i.Particles == kind).SelectMany(i => i.Passes)) RenderingServer.MaterialSetShader(material, rid);
        }
    }

    /// <summary>
    /// The godot materials for one property block (or none): one per pass of multi pass shaders (ShaderInstance.PassValues),
    /// chained with next_pass
    /// </summary>
    private class Copy
    {
        public PropertyBlock Block;
        public bool Invisible;
        /// <summary>
        /// One of ShaderVariant.Particle* or Sky, or 0
        /// </summary>
        public ShaderVariant Particles;
        /// <summary>
        /// What it reflects, null for ReflectionProbes.Default
        /// </summary>
        public ProbeSet Probes;
        public Place Place;
        public Rid[] Passes;
        public int Users;
    }
    /// <summary>
    /// Where a renderer with several materials needs this one, see MeshInstance.GetDrawn
    /// </summary>
    /// <param name="Raise">Added to the render priority</param>
    /// <param name="Pass">Only this pass, counted from 1. 0 for all of them</param>
    public readonly record struct Place(int Raise, int Pass);
    /// <summary>
    /// How many passes this has if they can be drawn by a renderer each, otherwise 1. More would be too slow
    /// </summary>
    public int SeparatePasses => !IsDrawnOpaque && PassCount <= 4 ? PassCount : 1;
    public int PassCount => Mathf.Max(Shader?.PassValues.Length ?? 0, 1);
    //copies are added and removed on the main thread, while materials change on another one. don't call anything that waits for
    //the main thread while holding the lock, which is why ColorUniforms is always read before
    private readonly object _lock = new();
    private readonly List<Copy> _copies;
    private Rid _shaderRid;
    private readonly Dictionary<StringName, Variant> _params = new();
    public IReadOnlyDictionary<StringName, Variant> Parameters => _params;
    /// <summary>
    /// Packed ids of the assigned textures by property, including ones that don't exist (yet)
    /// </summary>
    public readonly Dictionary<int, int> TextureIds = new();

    public MaterialInstance() => _copies = [new Copy { Passes = [MaterialRid] }];

    /// <summary>
    /// The material with a property block applied. Every call needs a call to Release later. Main thread only
    /// </summary>
    /// <param name="invisible">Only writes the stencil. For materials that start a mask</param>
    /// <param name="probes">What it reflects, null for ReflectionProbes.Default. Only if UsesProbes</param>
    public Rid Acquire(PropertyBlock block, bool invisible = false, ProbeSet probes = null, Place place = default)
    {
        if (block is null && !invisible && probes is null && place == default) return MaterialRid;
        return AcquireCopy(block, invisible, 0, probes, place);
    }
    /// <summary>
    /// The material for particles, which have a shader of their own. Every call needs a call to ReleaseParticles later. Main thread only
    /// </summary>
    /// <param name="kind">One of ShaderVariant.Particle*</param>
    public Rid AcquireParticles(ShaderVariant kind)
    {
        lock (_particleShaders)
        {
            _particleShaders.TryAdd(kind, default);
            UpdateParticleShader(kind);
        }
        return AcquireCopy(null, false, kind);
    }
    /// <summary>
    /// The material as a skybox, only if the shader has a version for that (HasSkyVersion). Needs a call to ReleaseSky later. Main thread only
    /// </summary>
    public Rid AcquireSky() => AcquireParticles(ShaderVariant.Sky);
    //the shader stays until the material is gone, the sky would be black for a moment if it had to be compiled again
    public void ReleaseSky() => ReleaseCopy(null, false, ShaderVariant.Sky);
    private Rid AcquireCopy(PropertyBlock block, bool invisible, ShaderVariant particles, ProbeSet probes = null, Place place = default)
    {
        _ = Shader?.ColorUniforms;
        lock (_lock)
        {
            var copy = _copies.Find(i => i.Block == block && i.Invisible == invisible && i.Particles == particles && Equals(i.Probes, probes) && i.Place == place);
            if (copy is null)
            {
                copy = new Copy { Block = block, Invisible = invisible, Particles = particles, Probes = probes, Place = place, Passes = [RenderingServer.MaterialCreate()] };
                if (block is not null) block.Changed += OnBlockChanged;
                _copies.Add(copy);
                RenderingServer.MaterialSetShader(copy.Passes[0], ShaderOf(copy));
                ApplyParams(copy, copy.Passes[0]);
                UpdatePasses(copy);
                UpdatePassPriorities(copy);
            }
            copy.Users++;
            return copy.Passes[0];
        }
    }
    public void Release(PropertyBlock block, bool invisible = false, ProbeSet probes = null, Place place = default)
    {
        if (block is null && !invisible && probes is null && place == default) return;
        ReleaseCopy(block, invisible, 0, probes, place);
    }
    public void ReleaseParticles(ShaderVariant kind)
    {
        if (!ReleaseCopy(null, false, kind)) return;
        lock (_particleShaders)
            _particleShaders.TryRemove(kind, out _);
    }
    private bool ReleaseCopy(PropertyBlock block, bool invisible, ShaderVariant particles, ProbeSet probes = null, Place place = default)
    {
        lock (_lock)
        {
            var copy = _copies.Find(i => i.Block == block && i.Invisible == invisible && i.Particles == particles && Equals(i.Probes, probes) && i.Place == place);
            if (copy is null || --copy.Users > 0) return false;
            _copies.Remove(copy);
            if (block is not null) block.Changed -= OnBlockChanged;
            foreach (var material in copy.Passes) RenderingServer.FreeRid(material);
            return true;
        }
    }
    private void OnBlockChanged(PropertyBlock block, StringName name, Variant value)
    {
        var converted = ConvertColor(name, value);
        lock (_lock)
        {
            //the handler is added once per copy, setting it twice doesn't matter
            foreach (var material in _copies.Where(i => i.Block == block).SelectMany(i => i.Passes)) RenderingServer.MaterialSetParam(material, name, converted);
        }
    }
    /// <summary>
    /// Whether what it reflects matters
    /// </summary>
    public bool UsesProbes => Shader?.UsesProbes ?? false;
    /// <summary>
    /// Whether unity draws this without deferred rendering, see ReflectionProbes
    /// </summary>
    public bool ProbesPerObject => RenderQueue > 2500 || (Shader?.ProbesPerObject ?? false);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<MaterialInstance, bool> UsingProbes = new();
    /// <summary>
    /// Has to be called after ReflectionProbes.Default changed
    /// </summary>
    public static void UpdateAllDefaultProbes()
    {
        foreach (var material in UsingProbes.Keys) material.UpdateDefaultProbes();
    }
    private void UpdateDefaultProbes()
    {
        if (!UsesProbes) return;
        lock (_lock)
            foreach (var copy in _copies)
                if (copy.Probes is null)
                    foreach (var material in copy.Passes) ApplyProbes(copy, material);
    }
    private void ApplyProbes(Copy copy, Rid material)
    {
        if (!UsesProbes || (copy.Probes ?? ReflectionProbes.Default?.Get(this)) is not { } probes) return;
        foreach (var (name, value) in probes.Parameters) RenderingServer.MaterialSetParam(material, name, value);
    }
    private Rid ShaderOf(Copy copy) => copy.Particles != 0 ? _particleShaders.GetValueOrDefault(copy.Particles).rid : copy.Invisible ? _invisibleShaderRid : _shaderRid;

    private void ApplyParams(Copy copy, Rid material)
    {
        ApplyProbes(copy, material);
        foreach (var (name, value) in _params) RenderingServer.MaterialSetParam(material, name, ConvertColor(name, value));
        if (copy.Block is null) return;
        foreach (var (name, value) in copy.Block.Values) RenderingServer.MaterialSetParam(material, name, ConvertColor(name, value));
    }

    private void SetShaderRid(Rid shader)
    {
        lock (_lock)
        {
            _shaderRid = shader;
            foreach (var material in _copies.Where(i => !i.Invisible && i.Particles == 0).SelectMany(i => i.Passes)) RenderingServer.MaterialSetShader(material, shader);
        }
    }

    private void UpdatePassPriorities()
    {
        lock (_lock)
            foreach (var copy in _copies) UpdatePassPriorities(copy);
    }
    /// <summary>
    /// Unity draws passes in order. godot sorts surfaces with the same depth and priority arbitrarily, so each pass needs its own
    /// </summary>
    private void UpdatePassPriorities(Copy copy)
    {
        var first = Mathf.Min(BasePriority + copy.Place.Raise, 128 - copy.Passes.Length);
        for (var i = 0; i < copy.Passes.Length; i++) RenderingServer.MaterialSetRenderPriority(copy.Passes[i], first + i);
    }

    private void UpdatePasses()
    {
        _ = Shader?.ColorUniforms;
        lock (_lock)
            foreach (var copy in _copies) UpdatePasses(copy);
    }
    /// <summary>
    /// Creates or frees the extra pass materials for the current shader, and sets each pass' uniform
    /// </summary>
    private void UpdatePasses(Copy copy)
    {
        var values = Shader?.PassValues ?? [];
        if (copy.Place.Pass > 0) values = values.Skip(copy.Place.Pass - 1).Take(1).ToArray();
        var count = Mathf.Max(values.Length, 1);
        if (copy.Passes.Length != count)
        {
            var old = copy.Passes;
            foreach (var material in old.Skip(count)) RenderingServer.FreeRid(material);
            copy.Passes = old.Take(count).Concat(Enumerable.Range(0, Mathf.Max(count - old.Length, 0)).Select(_ =>
            {
                var material = RenderingServer.MaterialCreate();
                RenderingServer.MaterialSetShader(material, ShaderOf(copy));
                ApplyParams(copy, material);
                return material;
            })).ToArray();
            for (var i = 0; i < count; i++)
                RenderingServer.MaterialSetNextPass(copy.Passes[i], i + 1 < count ? copy.Passes[i + 1] : new Rid());
            UpdatePassPriorities(copy);
        }
        for (var i = 0; i < values.Length; i++) RenderingServer.MaterialSetParam(copy.Passes[i], Shader.PassUniform, values[i]);
    }

    //TODO: apparently frooxengine just doesn't remove materials? uhhhhhhh?
    public void Cleanup()
    {
        foreach (var material in _copies.SelectMany(i => i.Passes)) RenderingServer.FreeRid(material);
        _copies.Clear();
        lock (_particleShaders)
            _particleShaders.TryRemove(ShaderVariant.Sky, out _); //see ReleaseSky
        //_paramCache.Clear();
        foreach (var entry in _textureCache.Values)
            if (entry is not null) entry.FlagsChanged -= EntryOnFlagsChanged;
        _textureCache.Clear();
    }
}
