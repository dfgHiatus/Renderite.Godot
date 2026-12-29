using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Renderite.Shared;

namespace Renderite.Godot.Source.Scene;

public class MeshInstance : AssetSceneInstance
{
    public MeshAsset Mesh
    {
        get;
        set
        {
            if (field == value) return;
            if (field is not null) field.MeshChanged -= OnMeshAssetChanged;
            field = value;
            if (InstanceRid == NullRid) return;
            InstanceValid = Mesh is not null;
            _currentBase = null; //force the base to be set again
            UpdateMaterials();
            if (field is not null) field.MeshChanged += OnMeshAssetChanged;
            OnMeshChanged();
        }
    }
    public MaterialInstance[] Materials = [];
    /// <summary>
    /// By material index, can be shorter than Materials or contain null
    /// </summary>
    public PropertyBlock[] PropertyBlocks = [];

    private List<(MaterialInstance material, PropertyBlock block, ProbeSet probes, MaterialInstance.Place place)> _acquired = [];
    private void SetMaterials(IReadOnlyList<(int index, MaterialInstance.Place place)> drawn, Action<List<Rid>> apply)
    {
        var previous = _acquired;
        var used = drawn.Select(i =>
        {
            var material = Materials.ElementAtOrDefault(i.index);
            return (material, block: PropertyBlocks.ElementAtOrDefault(i.index), probes: material is { UsesProbes: true } ? Probes?.Get(material) : null, i.place);
        }).ToArray();
        _acquired = used.Where(i => i.material is not null).ToList();
        apply(used.Select(i => i.material?.Acquire(i.block, false, i.probes, i.place) ?? new Rid()).ToList());
        //only now, so materials that are still used aren't made again
        foreach (var (material, block, probes, place) in previous) material.Release(block, false, probes, place);
    }

    /// <summary>
    /// What to draw, in unity's order. Godot sorts transparent materials by the offset of their layer, but opaque ones only by priority and then
    /// by shader and material. So if they're in the same place, each one's priority has to be higher than that of the one before
    /// </summary>
    /// <param name="layers">Whether each one is drawn by an instance of its own</param>
    private List<(int index, MaterialInstance.Place place)> GetDrawn(int count, bool layers)
    {
        var result = new List<(int, MaterialInstance.Place)>();
        var isStacked = Mesh.HasStackedSurfaces || count > Mesh.SurfaceCount;
        int lastOpaque = int.MinValue, lastTransparent = int.MinValue;
        foreach (var index in Enumerable.Range(0, count).OrderBy(i => Materials.ElementAtOrDefault(i)?.DrawOrder(i) ?? (0, 0, 0, i)))
        {
            var material = Materials.ElementAtOrDefault(index);
            if (material is null)
            {
                //unity's stand-in for missing materials is behind the others, so where it's drawn over one it can't be seen
                if (index < Mesh.SurfaceCount) result.Add((index, default));
                continue;
            }
            var priority = material.BasePriority;
            if (material.IsDrawnOpaque)
            {
                if (isStacked && lastOpaque != int.MinValue) priority = Mathf.Max(priority, lastOpaque + 1);
                lastOpaque = priority + material.PassCount - 1;
            }
            else if (layers)
            {
                var passes = material.SeparatePasses;
                //the others are only raised for shaders with too many passes, whose priorities increase
                if (lastTransparent != int.MinValue) priority = Mathf.Max(priority, lastTransparent);
                lastTransparent = passes > 1 ? priority : priority + material.PassCount - 1;
                if (passes > 1)
                {
                    for (var pass = 1; pass <= passes; pass++) result.Add((index, new MaterialInstance.Place(priority - material.BasePriority, pass)));
                    continue;
                }
            }
            result.Add((index, new MaterialInstance.Place(priority - material.BasePriority, 0)));
        }
        return result;
    }
    /// <summary>
    /// What this reflects, null for ReflectionProbes.Default
    /// </summary>
    public MeshProbes Probes
    {
        get;
        set
        {
            if (Equals(field, value)) return;
            field = value;
            if (Materials.Any(i => i is { UsesProbes: true })) UpdateMaterials();
        }
    }
    /// <summary>
    /// Bounds in the world, what unity picks the probes by
    /// </summary>
    public virtual Aabb GlobalBounds => Base.GlobalTransform * Mesh.Bounds;
    public int SortingOrder { get; private set; }
    private bool _overlay;
    private bool IsOrdered => SortingOrder != 0 || _overlay;

    public void SetSortingOrder(int order, bool overlay)
    {
        SortingOrder = order;
        _overlay = overlay;
    }

    /// <summary>
    /// Draw order in the form godot supports: transparent objects are sorted by distance minus this offset, back to front. It
    /// only affects sorting. Like in unity the sorting order wins over the distance. A step of 512
    /// is more than the distances between UI, and the largest where floats are still exact enough for layer, the position among
    /// the surfaces of the same mesh. The overlay (dash) comes after the world, whose UI only uses negative orders too
    /// </summary>
    private float SortingOffset(int layer) =>
        IsOrdered ? (SortingOrder + (_overlay ? 32768f : 0f)) * 512f + layer : layer / 4096f;

    private MaterialInstance[] _watchedMaterials = [];
    private Rid? _currentBase;

    /// <summary>
    /// The mesh variant the materials need (see MeshAsset.GetVariantMesh). There's only one mesh per instance, so if
    /// materials disagree the first one that needs a variant wins
    /// </summary>
    public MeshVariant MeshVariant =>
        Materials.Select(i => i?.MeshVariant ?? MeshVariant.Default).FirstOrDefault(i => i is not MeshVariant.Default);

    //materials change on other threads, but layers can only be changed on the main thread
    private static readonly ConcurrentQueue<MeshInstance> Changed = new();
    public static void RefreshChanged()
    {
        while (Changed.TryDequeue(out var mesh))
            if (mesh.Initialized) mesh.UpdateMaterials();
    }
    private static bool IsMainThread => OS.GetThreadCallerId() == OS.GetMainThreadId();

    //godot sorts whole objects, so if the order of the surfaces matters each is drawn by an instance of its own
    private Rid[] _layers = [];
    protected IReadOnlyList<Rid> Layers => _layers;
    //surfaces without a material aren't drawn, like in unity. Null means there is one that's missing
    private int LayerCount => Mesh is null or { SurfaceCount: 0 } ? 0 : Materials.Length;
    private bool NeedsLayers() => Mesh is not null && Materials.Length < Mesh.SurfaceCount || LayerCount > 1 && (IsOrdered || LayerCount > MeshAsset.MaxSurfaces
        || Materials.Skip(Mesh.SurfaceCount).Any(i => i is not null) || Materials.Count(i => i is { IsDrawnOpaque: false }) > 1);

    public void UpdateMaterials()
    {
        if (!IsMainThread)
        {
            Changed.Enqueue(this);
            return;
        }
        if (InstanceRid != NullRid)
        {
            Register();
            MaterialsCastShadows = Materials.Any(i => i?.Shader is { CastsShadows: true });
            if (SortingOrder != 0)
                foreach (var mat in Materials)
                    if (mat is not null) mat.IgnorePriority = true;
            if (NeedsLayers())
            {
                UpdateLayers();
                return;
            }
            ClearLayers();
            RenderingServer.InstanceSetPivotData(InstanceRid, SortingOffset(0), !IsOrdered);
        }
        WatchMaterials();
        UpdateBase();
        if (!InstanceValid) return;
        var matCount = Mathf.Min(Mesh.SurfaceCount, MeshAsset.MaxSurfaces);
        var drawn = GetDrawn(matCount, false);
        SetMaterials(drawn, materials =>
        {
            for (var i = 0; i < drawn.Count; i++) RenderingServer.InstanceSetSurfaceOverrideMaterial(InstanceRid, drawn[i].index, materials[i]);
        });
    }

    private void UpdateLayers()
    {
        WatchMaterials();
        if (!InstanceValid) return;
        var drawn = GetDrawn(LayerCount, true);
        var count = drawn.Count;
        if (_layers.Length != count || count == 0)
        {
            ClearLayers();
            _layers = new Rid[count];
            for (var i = 0; i < count; i++)
            {
                _layers[i] = RenderingServer.InstanceCreate();
                RenderingServer.InstanceSetScenario(_layers[i], Main.Scenario);
                RenderingServer.InstanceGeometrySetCastShadowsSetting(_layers[i], ActualShadowCasting);
            }
            _currentBase = NullRid;
            RenderingServer.InstanceSetBase(InstanceRid, NullRid);
            UpdateTransform();
            OnVisibilityChanged();
            UpdateLayerMask();
        }
        var surfaces = Mesh.SurfaceCount;
        SetMaterials(drawn, materials =>
        {
            for (var i = 0; i < count; i++)
            {
                //materials beyond the last surface draw that one again, also like unity
                RenderingServer.InstanceSetBase(_layers[i], GetLayerMesh(MeshVariant, Mathf.Min(drawn[i].index, surfaces - 1)));
                RenderingServer.InstanceSetSurfaceOverrideMaterial(_layers[i], 0, materials[i]);
                RenderingServer.InstanceSetPivotData(_layers[i], SortingOffset(i), !IsOrdered);
            }
        });
        OnBaseChanged();
    }
    private void ClearLayers()
    {
        if (_layers.Length == 0) return;
        foreach (var layer in _layers) RenderingServer.FreeRid(layer);
        _layers = [];
        _currentBase = null; //force the base to be set again
    }

    //renderers that start or end a nested UI mask (MaterialInstance.ConvertNestedMask), and ones with a filter
    private static readonly Dictionary<TransformNode, HashSet<MeshInstance>> MaskStarts = new();
    private static readonly HashSet<MeshInstance> MaskEnds = [];
    public static readonly HashSet<MeshInstance> Filters = [];
    private TransformNode _maskNode;
    private void Register()
    {
        var node = Materials.Any(i => i?.Mask.Type is MaterialInstance.NestedMaskType.Start) ? Base : null;
        if (node != _maskNode)
        {
            if (_maskNode is not null && MaskStarts.TryGetValue(_maskNode, out var old) && old.Remove(this) && old.Count == 0) MaskStarts.Remove(_maskNode);
            _maskNode = node;
            if (node is not null)
            {
                if (!MaskStarts.TryGetValue(node, out var starts)) MaskStarts[node] = starts = [];
                starts.Add(this);
            }
        }

        if (Materials.Any(i => i?.Mask is { Type: MaterialInstance.NestedMaskType.End, Level: > 1 })) MaskEnds.Add(this);
        else if (MaskEnds.Remove(this)) ClearRestoredMasks();

        if (Materials.Any(i => i?.Shader?.IsFilter ?? false)) Filters.Add(this);
        else Filters.Remove(this);
    }

    /// <summary>
    /// Another drawing of an outer mask, where an inner one ends
    /// </summary>
    private class RestoredMask
    {
        public Rid Instance;
        public MaterialInstance Material;
        public PropertyBlock Block;
        public (Rid mesh, Rid material, Transform3D transform, float offset, uint layers, bool visible) State;
    }
    private readonly List<RestoredMask> _restoredMasks = [];

    /// <summary>
    /// Godot can't remove an inner UI mask from the stencil buffer. The masks around it are drawn again (invisible) instead, from
    /// the outermost to the innermost, which replaces it. Resonite puts the renderers of a mask on a child of the outer one's
    /// node. Called every frame, after everything else has been updated
    /// </summary>
    public static void RestoreMasks()
    {
        foreach (var mesh in MaskEnds) mesh.UpdateRestoredMasks();
    }
    private void UpdateRestoredMasks()
    {
        var level = Materials.Max(i => i?.Mask.Type is MaterialInstance.NestedMaskType.End ? i.Mask.Level : 0);
        var outer = new (MeshInstance mesh, int surface)[level]; //by level, the first is unused
        if (InstanceValid && Base.IsVisibleInTree())
            for (var node = Base.GetParent() as TransformNode; node is not null; node = node.GetParent() as TransformNode)
            {
                if (!MaskStarts.TryGetValue(node, out var starts)) continue;
                foreach (var mesh in starts)
                {
                    if (!mesh.InstanceValid) continue;
                    for (var i = 0; i < mesh.Materials.Length; i++)
                        if (mesh.Materials[i]?.Mask is { Type: MaterialInstance.NestedMaskType.Start } mask && mask.Level < level && (outer[mask.Level].mesh is null || IsSameView(mesh) && !IsSameView(outer[mask.Level].mesh)))
                            outer[mask.Level] = (mesh, i);
                }
                if (outer.Length > 1 && outer[1].mesh is not null) break;
            }

        var count = 0;
        for (var i = 1; i < level; i++)
        {
            var (mesh, surface) = outer[i];
            if (mesh is null) continue;
            if (count == _restoredMasks.Count)
            {
                var added = new RestoredMask { Instance = RenderingServer.InstanceCreate() };
                RenderingServer.InstanceSetScenario(added.Instance, Main.Scenario);
                RenderingServer.InstanceGeometrySetCastShadowsSetting(added.Instance, RenderingServer.ShadowCastingSetting.Off);
                _restoredMasks.Add(added);
            }
            var restored = _restoredMasks[count++];
            var material = mesh.Materials[surface];
            var block = mesh.PropertyBlocks.ElementAtOrDefault(surface);
            var rid = restored.State.material;
            if (material != restored.Material || block != restored.Block)
            {
                rid = material.Acquire(block, true);
                restored.Material?.Release(restored.Block, true);
                (restored.Material, restored.Block) = (material, block);
            }
            var state = (mesh.Mesh.GetLayerMesh(mesh.MeshVariant, Mathf.Min(surface, mesh.Mesh.SurfaceCount - 1)), rid, mesh.GlobalTransform,
                SortingOffset(count), LayerMask, true);
            Apply(restored, state);
        }
        for (; count < _restoredMasks.Count; count++) Apply(_restoredMasks[count], _restoredMasks[count].State with { visible = false });
    }
    private static void Apply(RestoredMask mask, (Rid mesh, Rid material, Transform3D transform, float offset, uint layers, bool visible) state)
    {
        var old = mask.State;
        if (state == old) return;
        mask.State = state;
        if (state.mesh != old.mesh) RenderingServer.InstanceSetBase(mask.Instance, state.mesh);
        //setting the mesh resets it
        if (state.mesh != old.mesh || state.material != old.material) RenderingServer.InstanceSetSurfaceOverrideMaterial(mask.Instance, 0, state.material);
        if (state.transform != old.transform) RenderingServer.InstanceSetTransform(mask.Instance, state.transform);
        if (state.offset != old.offset) RenderingServer.InstanceSetPivotData(mask.Instance, state.offset, false);
        if (state.layers != old.layers) RenderingServer.InstanceSetLayerMask(mask.Instance, state.layers);
        if (state.visible != old.visible) RenderingServer.InstanceSetVisible(mask.Instance, state.visible);
    }
    private void ClearRestoredMasks()
    {
        foreach (var mask in _restoredMasks)
        {
            RenderingServer.FreeRid(mask.Instance);
            mask.Material?.Release(mask.Block, true);
        }
        _restoredMasks.Clear();
    }

    /// <summary>
    /// Bits of the cameras that draw this for a filter in front of it, see FilterBackdrop
    /// </summary>
    public uint BackdropMask
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (InstanceRid != NullRid) UpdateLayerMask();
        }
    }
    //first the overrides, because the LOD levels need to know which cameras are left
    private uint LayerMask => LodVisibility is 0 ? 0 : LodCameras.Restrict(RestrictContexts(Base.LayerMask), LodVisibility) | RestrictContexts(BackdropMask);
    private uint RestrictContexts(uint mask) => _contexts is ViewContexts.All || mask == 0 ? mask : ViewContexts.Restrict(mask, _contexts);

    /// <summary>
    /// The group that decides who sees this, or null
    /// </summary>
    public LodGroupInstance LodGroup;
    /// <summary>
    /// Which cameras see this, see LodCameras. It can still be hidden for other reasons
    /// </summary>
    public uint LodVisibility { get; private set; } = LodCameras.All;
    /// <param name="force">Applies it even if it's the same, because the cameras changed</param>
    public void SetLodVisibility(uint visibility, bool force = false)
    {
        foreach (var copy in Copies.Values) copy.SetLodVisibility(visibility, force);
        if (visibility == LodVisibility && !force) return;
        var wasShown = LodVisibility != 0;
        LodVisibility = visibility;
        if (InstanceRid == NullRid) return;
        UpdateLayerMask();
        if (wasShown != (visibility != 0)) OnVisibilityChanged();
    }

    /// <summary>
    /// Bounds without any movement of bones, and what they're relative to. Null if there's no mesh yet
    /// </summary>
    public virtual (TransformNode node, Aabb bounds)? LocalBounds => Mesh is { SurfaceCount: > 0 } ? (Base, Mesh.Bounds) : null;

    /// <summary>
    /// What changes this renderer for some cameras, see ViewOverrides
    /// </summary>
    public readonly List<MaterialOverrideInstance> MaterialOverrides = [];
    /// <summary>
    /// The contexts in which this looks different, see ViewContexts.Bit
    /// </summary>
    public uint OverriddenContexts => MaterialOverrides.Aggregate(MovedContexts, (sum, i) => sum | ViewContexts.Bit(i.Context));
    protected virtual uint MovedContexts => Base.OverriddenContexts;
    public readonly Dictionary<RenderingContext, MeshInstance> Copies = new();

    protected MeshInstance Original { get; private set; }
    /// <summary>
    /// The context this copy is for
    /// </summary>
    protected RenderingContext CopyContext { get; private set; }
    public bool IsCopy => Original is not null;
    private bool IsSameView(MeshInstance other) => IsCopy == other.IsCopy && CopyContext == other.CopyContext;
    protected virtual MeshInstance CreateSame() => new();
    public MeshInstance CreateCopy(RenderingContext context)
    {
        var copy = CreateSame();
        copy.Original = this;
        copy.CopyContext = context;
        copy.Initialize(Base);
        return copy;
    }
    /// <summary>
    /// Gives a copy everything the original has, except for what's overridden
    /// </summary>
    public virtual void UpdateCopy()
    {
        var materials = Original.Materials.ToArray();
        foreach (var item in Original.MaterialOverrides)
            if (item.Context == CopyContext) item.Apply(materials);
        var changed = !materials.AsSpan().SequenceEqual(Materials) || !Original.PropertyBlocks.AsSpan().SequenceEqual(PropertyBlocks)
            || SortingOrder != Original.SortingOrder || _overlay != Original._overlay;
        if (changed)
        {
            Materials = materials;
            PropertyBlocks = Original.PropertyBlocks;
            SetSortingOrder(Original.SortingOrder, Original._overlay);
        }
        ShadowCasting = Original.ShadowCasting;
        Probes = Original.Probes;
        BackdropMask = Original.BackdropMask;
        SetLodVisibility(Original.LodVisibility);
        if (Mesh != Original.Mesh) Mesh = Original.Mesh; //also updates the materials
        else if (changed) UpdateMaterials();
        UpdateTransform();
    }

    private uint _contexts = ViewContexts.All;
    /// <param name="contexts">The contexts whose cameras see this</param>
    /// <param name="viewsChanged">The result of ViewContexts.Update</param>
    public void SetContexts(uint contexts, bool viewsChanged)
    {
        if (_contexts == contexts && !viewsChanged) return;
        _contexts = contexts;
        UpdateLayerMask();
    }
    private bool MaterialsCastShadows
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateShadowCasting();
        }
    } = true;
    protected override bool IsShown => LodVisibility != 0 && base.IsShown && (MaterialsCastShadows || ShadowCasting is not RenderingServer.ShadowCastingSetting.ShadowsOnly);

    protected override Transform3D GlobalTransform => IsCopy ? Base.GetGlobalTransform(CopyContext) : base.GlobalTransform;
    protected override void BaseOnGlobalTransformChanged(TransformNode obj)
    {
        if (!IsCopy) base.BaseOnGlobalTransformChanged(obj); //UpdateCopy does it
    }

    protected override void UpdateTransform()
    {
        base.UpdateTransform();
        ReflectionProbes.Invalidate(this);
        foreach (var layer in _layers) RenderingServer.InstanceSetTransform(layer, GlobalTransform);
    }
    protected override void UpdateLayerMask()
    {
        var mask = LayerMask;
        RenderingServer.InstanceSetLayerMask(InstanceRid, mask);
        foreach (var layer in _layers) RenderingServer.InstanceSetLayerMask(layer, mask);
        ViewOverrides.Invalidate(this);
    }
    protected override void OnVisibilityChanged()
    {
        base.OnVisibilityChanged();
        foreach (var layer in _layers) RenderingServer.InstanceSetVisible(layer, IsShown);
    }

    protected virtual Rid GetBaseMesh(MeshVariant variant) => Mesh.GetVariantMesh(variant);
    protected virtual Rid GetLayerMesh(MeshVariant variant, int surface) => Mesh.GetLayerMesh(variant, surface);

    /// <summary>
    /// Switches between the regular mesh and its variants, depending on the materials
    /// </summary>
    private void UpdateBase()
    {
        if (InstanceRid == NullRid) return;
        var newBase = Mesh is null ? NullRid : GetBaseMesh(MeshVariant);
        if (_currentBase == newBase) return;
        _currentBase = newBase;
        RenderingServer.InstanceSetBase(InstanceRid, newBase);
        OnBaseChanged();
    }

    /// <summary>
    /// Materials can change shader after they've been assigned, which can change whether the barycentric mesh is needed
    /// </summary>
    private void WatchMaterials()
    {
        foreach (var mat in _watchedMaterials)
            if (mat is not null) mat.ShaderChanged -= OnMaterialShaderChanged;
        _watchedMaterials = Materials.ToArray();
        foreach (var mat in _watchedMaterials)
            if (mat is not null) mat.ShaderChanged += OnMaterialShaderChanged;
    }
    private void OnMaterialShaderChanged(MaterialInstance obj) => UpdateMaterials();

    public RenderingServer.ShadowCastingSetting ShadowCasting
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            UpdateShadowCasting();
        }
    } = (RenderingServer.ShadowCastingSetting)(-1);
    private RenderingServer.ShadowCastingSetting ActualShadowCasting => MaterialsCastShadows ? ShadowCasting : RenderingServer.ShadowCastingSetting.Off;
    private void UpdateShadowCasting()
    {
        RenderingServer.InstanceGeometrySetCastShadowsSetting(InstanceRid, ActualShadowCasting);
        foreach (var layer in _layers) RenderingServer.InstanceGeometrySetCastShadowsSetting(layer, ActualShadowCasting);
        OnVisibilityChanged();
    }

    protected virtual void OnMeshChanged()
    {

    }
    /// <summary>
    /// Called after the base mesh of the instance or its layers changed (this resets surface overrides, blend shape weights, etc)
    /// </summary>
    protected virtual void OnBaseChanged()
    {

    }
    protected virtual void OnMeshAssetChanged()
    {
        UpdateMaterials();
        ReflectionProbes.Invalidate(this);
    }
    public override void Cleanup()
    {
        LodGroup?.Forget(this);
        LodVisibility = LodCameras.All;
        ViewOverrides.ClearCopies(this, 0);
        base.Cleanup();
        ClearLayers();
        Mesh = null;
        Materials = [];
        PropertyBlocks = [];
        SetMaterials([], _ => { });
        WatchMaterials();
        Register();
        _currentBase = null;
    }
}
