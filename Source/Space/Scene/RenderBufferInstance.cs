using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using Renderite.Shared;
using Renderite.Godot.Source.Helpers;

namespace Renderite.Godot.Source.Scene;

/// <summary>
/// Draws the data of a RenderBuffer: particles or trails. Like in unity they don't cast shadows, and are drawn in the order of the buffer
/// </summary>
public abstract class RenderBufferInstance<T> : AssetSceneInstance where T : class, new()
{
    protected RenderBuffer<T> Buffer { get; private set; }
    protected MaterialInstance Material { get; private set; }
    protected T Data => Buffer?.Data;

    private MaterialInstance _acquired;
    private ShaderVariant _acquiredKind;

    protected override void OnInitialize()
    {
        RenderingServer.InstanceGeometrySetCastShadowsSetting(InstanceRid, RenderingServer.ShadowCastingSetting.Off);
    }

    protected void SetState(RenderBuffer<T> buffer, MaterialInstance material, bool overlay)
    {
        if (buffer != Buffer)
        {
            if (Buffer is not null) Buffer.Changed -= UpdateData;
            Buffer = buffer;
            if (Buffer is not null) Buffer.Changed += UpdateData;
        }
        Material = material;
        //the overlay comes after the world, see MeshInstance.SortingOffset
        RenderingServer.InstanceSetPivotData(InstanceRid, overlay ? 32768f * 512f : 0f, !overlay);
        UpdateData();
    }

    /// <summary>
    /// The data or state changed
    /// </summary>
    protected abstract void UpdateData();

    /// <param name="kind">One of ShaderVariant.Particle*, or 0 for the regular shader</param>
    protected void SetMaterial(ShaderVariant kind)
    {
        if (Material == _acquired && kind == _acquiredKind) return;
        var (old, oldKind) = (_acquired, _acquiredKind);
        (_acquired, _acquiredKind) = (Material, kind);
        RenderingServer.InstanceGeometrySetMaterialOverride(InstanceRid, Material is null ? NullRid : kind == 0 ? Material.Acquire(null) : Material.AcquireParticles(kind));
        if (oldKind != 0) old?.ReleaseParticles(oldKind);
    }

    /// <summary>
    /// The largest scale of the node relative to its own on each axis. What the shader adds isn't in the space of the node
    /// </summary>
    protected static Vector3 RelativeScale(Vector3 scale)
    {
        var largest = Mathf.Max(scale.X, Mathf.Max(scale.Y, scale.Z));
        return new Vector3(largest, largest, largest) / scale.Max(Vector3.One * Mathf.Max(largest * 1e-3f, 1e-9f));
    }
    protected Vector3 NodeScale => Base.SignedScale.Abs();
    /// <summary>
    /// Godot turns the triangles of mirrored nodes around, so that they still show their front. Unity's particles don't do that, they need the
    /// triangles in the other order here to look the same
    /// </summary>
    protected bool Mirrored => Base.GlobalTransform.Basis.Determinant() < 0f;

    protected override void UpdateLayerMask() => RenderingServer.InstanceSetLayerMask(InstanceRid, Base.LayerMask);

    public override void Cleanup()
    {
        if (Buffer is not null) Buffer.Changed -= UpdateData;
        Buffer = null;
        base.Cleanup();
        Material = null;
        if (_acquiredKind != 0) _acquired?.ReleaseParticles(_acquiredKind);
        _acquired = null;
        _acquiredKind = 0;
    }
}

/// <summary>
/// Particles as billboards or meshes
/// </summary>
public abstract class PointBufferInstance : RenderBufferInstance<PointData>
{
    private readonly Rid _multimesh = RenderingServer.MultimeshCreate();
    private int _capacity;
    private int _count;
    private Rid _mesh;
    private bool _mirrored;
    private Rid _reversed;
    private Aabb _bounds;

    protected override void OnInitialize()
    {
        base.OnInitialize();
        RenderingServer.InstanceSetBase(InstanceRid, _multimesh);
        InstanceValid = true;
    }

    /// <param name="meshChanged">Whether it can have different content than in the last call</param>
    protected void Show(Rid mesh, float reach, bool meshChanged = false)
    {
        var reverse = _mirrored && mesh != NullRid;
        if (mesh != _mesh || reverse != (_reversed != NullRid) || reverse && meshChanged)
        {
            _mesh = mesh;
            var old = _reversed;
            _reversed = reverse ? Reverse(mesh) : NullRid;
            RenderingServer.MultimeshSetMesh(_multimesh, reverse ? _reversed : mesh);
            if (old != NullRid) RenderingServer.FreeRid(old);
        }
        var data = Data;
        var count = mesh == NullRid || data is null ? 0 : data.Count;
        if (count > 0)
        {
            if (data.Capacity != _capacity)
            {
                _capacity = data.Capacity;
                RenderingServer.MultimeshAllocateData(_multimesh, _capacity, RenderingServer.MultimeshTransformFormat.Transform3D, true, true);
                _count = -1;
            }
            var bounds = data.Bounds;
            var grow = RelativeScale(NodeScale) * reach;
            bounds = new Aabb(bounds.Position - grow, bounds.Size + grow * 2f);
            if (bounds != _bounds)
            {
                _bounds = bounds;
                RenderingServer.MultimeshSetCustomAabb(_multimesh, bounds);
            }
            SetBuffer(data.Buffer);
        }
        if (count == _count) return;
        _count = count;
        RenderingServer.MultimeshSetVisibleInstances(_multimesh, count);
    }

    /// <summary>
    /// Not with MultimeshSetBuffer, because godot would think that the particle with the same index was the same one in the last frame. When
    /// one is gone others take its place, so the motion blur would see them jump. Like this they only move with the camera and their node
    /// </summary>
    private void SetBuffer(float[] data)
    {
        var buffer = RenderingServer.GetRenderingDevice() is null ? NullRid : RenderingServer.MultimeshGetBufferRdRid(_multimesh);
        if (buffer == NullRid)
        {
            RenderingServer.MultimeshSetBuffer(_multimesh, data);
            return;
        }
        var bytes = MemoryMarshal.AsBytes<float>(data);
        RenderingServer.GetRenderingDevice().BufferUpdate(buffer, 0, (uint)bytes.Length, bytes);
    }

    /// <summary>
    /// A copy with the triangles in the other order. Slow, but there are few mirrored particle systems
    /// </summary>
    private static Rid Reverse(Rid mesh)
    {
        var result = RenderingServer.MeshCreate();
        for (var i = 0; i < RenderingServer.MeshGetSurfaceCount(mesh); i++)
        {
            var surface = RenderingServer.MeshGetSurface(mesh, i);
            if (surface.TryGetValue("index_data", out var value) && surface["primitive"].AsInt32() == (int)RenderingServer.PrimitiveType.Triangles)
            {
                var data = value.AsByteArray();
                var size = data.Length / surface["index_count"].AsInt32();
                for (var index = 0; index + size * 3 <= data.Length; index += size * 3)
                    for (var j = 0; j < size; j++) (data[index + j], data[index + size + j]) = (data[index + size + j], data[index + j]);
                surface["index_data"] = data;
                surface.Remove("lods");
            }
            SafeCalls.AddSurface(result, surface);
        }
        return result;
    }

    private static readonly StringName[] NodeParameters = ["renderite_node0", "renderite_node1", "renderite_node2"];
    private static readonly StringName ParticleParameter = "renderite_particle";
    protected void SetParticleParameter(Vector4 value) => RenderingServer.InstanceGeometrySetShaderParameter(InstanceRid, ParticleParameter, value);
    protected override void UpdateTransform()
    {
        base.UpdateTransform();
        if (Mirrored != _mirrored)
        {
            _mirrored = !_mirrored;
            UpdateData();
        }
        var basis = Base.GlobalTransform.Basis;
        var inverse = Mathf.Abs(basis.Determinant()) > 1e-30f ? basis.Inverse() : Basis.Identity;
        var scale = Base.SignedScale;
        for (var i = 0; i < 3; i++)
            RenderingServer.InstanceGeometrySetShaderParameter(InstanceRid, NodeParameters[i], new Vector4(inverse[i].X, inverse[i].Y, inverse[i].Z, scale[i]));
    }

    public override void Cleanup()
    {
        base.Cleanup();
        RenderingServer.FreeRid(_multimesh);
        if (_reversed != NullRid) RenderingServer.FreeRid(_reversed);
    }
}

public class BillboardBufferInstance : PointBufferInstance
{
    private static Rid? _quad;
    /// <summary>
    /// The shader only uses the uvs, to place the corners
    /// </summary>
    private static Rid Quad
    {
        get
        {
            if (_quad is { } existing) return existing;
            var arrays = new global::Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = new Vector3[] { new(0.5f, 0.5f, 0), new(-0.5f, 0.5f, 0), new(-0.5f, -0.5f, 0), new(0.5f, -0.5f, 0) };
            arrays[(int)Mesh.ArrayType.Normal] = new Vector3[] { Vector3.Forward, Vector3.Forward, Vector3.Forward, Vector3.Forward };
            arrays[(int)Mesh.ArrayType.Tangent] = new float[] { -1, 0, 0, -1, -1, 0, 0, -1, -1, 0, 0, -1, -1, 0, 0, -1 };
            arrays[(int)Mesh.ArrayType.TexUV] = new Vector2[] { new(0, 1), new(1, 1), new(1, 0), new(0, 0) };
            arrays[(int)Mesh.ArrayType.Index] = new[] { 0, 1, 2, 0, 2, 3 };
            var mesh = RenderingServer.MeshCreate();
            SafeCalls.AddSurface(mesh, RenderingServer.PrimitiveType.Triangles, arrays);
            _quad = mesh;
            return mesh;
        }
    }

    private float _minSize;

    public void UpdateState(BillboardRenderBufferState state, bool overlay)
    {
        var manager = RendererManager.Instance.AssetManager;
        _minSize = state.minBillboardScreenSize;
        SetParticleParameter(new Vector4((int)state.alignment, state.minBillboardScreenSize, state.maxBillboardScreenSize, 0));
        SetState(manager.RenderBuffers.GetPoints(state.pointRenderBufferAssetId), manager.MaterialManager.Materials.GetValueOrDefault(state.materialAssetId), overlay);
    }
    protected override void UpdateData()
    {
        SetMaterial(ShaderVariant.ParticleBillboards);
        //far away particles with a smallest size on the screen can be any size
        Show(Material is null ? NullRid : Quad, _minSize > 0 ? 1e5f : Data?.MaxSize ?? 0);
    }
}

public class MeshBufferInstance : PointBufferInstance
{
    private MeshAsset _mesh;
    private MeshAlignment _alignment;
    private bool _needsShader;

    public void UpdateState(MeshRenderBufferState state, bool overlay)
    {
        var manager = RendererManager.Instance.AssetManager;
        var mesh = manager.GetMesh(state.meshAssetId);
        if (mesh != _mesh)
        {
            if (_mesh is not null) _mesh.MeshChanged -= OnMeshChanged;
            _mesh = mesh;
            if (_mesh is not null) _mesh.MeshChanged += OnMeshChanged;
        }
        _alignment = state.alignment;
        SetParticleParameter(new Vector4((int)state.alignment, 0, 0, 0));
        SetState(manager.RenderBuffers.GetPoints(state.pointRenderBufferAssetId), manager.MaterialManager.Materials.GetValueOrDefault(state.materialAssetId), overlay);
    }
    private bool _meshChanged;
    private void OnMeshChanged()
    {
        _meshChanged = true;
        UpdateData();
        _meshChanged = false;
    }
    protected override void UpdateData()
    {
        //godot can do everything else by itself. once needed it's kept, so there's no switching back and forth
        _needsShader |= Data is { Count: > 0 } data && (data.HasFrames || data.Stretched);
        SetMaterial(_needsShader || _alignment is MeshAlignment.View or MeshAlignment.Facing ? ShaderVariant.ParticleMeshes : 0);
        var bounds = _mesh?.Bounds ?? default;
        var radius = bounds.Position.Abs().Max(bounds.End.Abs()).Length();
        //unity's particles don't draw meshes with several submeshes at all
        Show(Material is null || _mesh is not { SurfaceCount: 1 } ? NullRid : _mesh.GetVariantMesh(Material.MeshVariant), radius * (Data?.MaxSize ?? 0), _meshChanged);
    }
    public override void Cleanup()
    {
        if (_mesh is not null) _mesh.MeshChanged -= OnMeshChanged;
        _mesh = null;
        base.Cleanup();
    }
}

public class TrailBufferInstance : RenderBufferInstance<TrailData>
{
    private readonly Rid _mesh = RenderingServer.MeshCreate();
    private int _capacity;
    private bool _mirrored;

    private static readonly StringName TrailParameter = "renderite_trail";

    public void UpdateState(TrailsRendererState state, bool overlay)
    {
        var manager = RendererManager.Instance.AssetManager;
        RenderingServer.InstanceGeometrySetShaderParameter(InstanceRid, TrailParameter, new Vector4((int)state.textureMode, state.generateLightingData ? 1 : 0, 0, 0));
        SetState(manager.RenderBuffers.GetTrails(state.trailsRenderBufferAssetId), manager.MaterialManager.Materials.GetValueOrDefault(state.materialAssetId), overlay);
    }

    protected override void UpdateData()
    {
        SetMaterial(ShaderVariant.ParticleTrails);
        if (Material is null || Data is not { Count: > 0 } data)
        {
            InstanceValid = false;
            RenderingServer.InstanceSetVisible(InstanceRid, false);
            return;
        }
        if (data.Capacity != _capacity || Mirrored != _mirrored)
        {
            _capacity = data.Capacity;
            _mirrored = Mirrored;
            RenderingServer.MeshClear(_mesh);
            SafeCalls.AddSurface(_mesh, RenderingServer.PrimitiveType.Triangles, CreateArrays(_capacity, _mirrored), Format);
            RenderingServer.InstanceSetBase(InstanceRid, _mesh);
        }
        data.Measure(Base.GlobalTransform.Basis);
        RenderingServer.MeshSurfaceUpdateVertexRegion(_mesh, 0, 0, System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.Vertices.AsSpan()));
        RenderingServer.MeshSurfaceUpdateAttributeRegion(_mesh, 0, 0, System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.Attributes.AsSpan()));
        var grow = RelativeScale(NodeScale) * data.MaxSize;
        RenderingServer.MeshSetCustomAabb(_mesh, new Aabb(data.Bounds.Position - grow, data.Bounds.Size + grow * 2f));
        InstanceValid = true;
    }

    private const RenderingServer.ArrayFormat Format = (RenderingServer.ArrayFormat)(
        (ulong)RenderingServer.ArrayCustomFormat.RgbaFloat << (int)RenderingServer.ArrayFormat.FormatCustom0Shift |
        (ulong)RenderingServer.ArrayCustomFormat.RgbaFloat << (int)RenderingServer.ArrayFormat.FormatCustom1Shift |
        (ulong)RenderingServer.ArrayCustomFormat.RgbaFloat << (int)RenderingServer.ArrayFormat.FormatCustom2Shift |
        (ulong)RenderingServer.ArrayCustomFormat.RgbaFloat << (int)RenderingServer.ArrayFormat.FormatCustom3Shift) |
        RenderingServer.ArrayFormat.FlagUseDynamicUpdate;

    /// <summary>
    /// A strip without data for this many points
    /// </summary>
    private static global::Godot.Collections.Array CreateArrays(int points, bool reverse)
    {
        var arrays = new global::Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new Vector3[points * 2];
        arrays[(int)Mesh.ArrayType.Color] = new Color[points * 2];
        arrays[(int)Mesh.ArrayType.TexUV] = new Vector2[points * 2];
        for (var i = 0; i < 4; i++) arrays[(int)Mesh.ArrayType.Custom0 + i] = new float[points * 2 * 4];
        var indices = new int[(points - 1) * 6];
        for (var i = 0; i < points - 1; i++)
        {
            var vertex = i * 2; //its v is 1, and the next one's 0
            (indices[i * 6], indices[i * 6 + 1], indices[i * 6 + 2]) = (vertex, vertex + 2, vertex + 1);
            (indices[i * 6 + 3], indices[i * 6 + 4], indices[i * 6 + 5]) = (vertex + 1, vertex + 2, vertex + 3);
            if (!reverse) continue;
            (indices[i * 6], indices[i * 6 + 1]) = (indices[i * 6 + 1], indices[i * 6]);
            (indices[i * 6 + 3], indices[i * 6 + 4]) = (indices[i * 6 + 4], indices[i * 6 + 3]);
        }
        arrays[(int)Mesh.ArrayType.Index] = indices;
        return arrays;
    }

    public override void Cleanup()
    {
        base.Cleanup();
        RenderingServer.FreeRid(_mesh);
    }
}
