using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Godot;
using Renderite.Godot.Source.Helpers;
using Renderite.Godot.Source.SharedMemory;
using Renderite.Shared;
using Array = Godot.Collections.Array;

namespace Renderite.Godot.Source;

public class MeshAsset
{
    /// <summary>
    /// Changes when the mesh is uploaded again
    /// </summary>
    public Rid AssetID => _content.Mesh;
    public Transform3D[] Skin => _content.Skin;
    public int SurfaceCount => _content.Formats.Count;
    /// <summary>
    /// Whether surfaces are in the same place, so their order matters even if they're opaque
    /// </summary>
    public bool HasStackedSurfaces => _content.HasStackedSurfaces;
    /// <summary>
    /// Null if it has none
    /// </summary>
    public MeshBlendshapes Blendshapes => _content.Blendshapes;
    /// <summary>
    /// A copy that can be deformed, for a mesh with blendshapes. Main thread only
    /// </summary>
    /// <param name="split">Whether each surface needs a mesh of its own, see DeformedMesh.GetMesh</param>
    public DeformedMesh CreateDeformedMesh(MeshVariant variant, bool split)
    {
        _deformedVariant = (int)variant;
        _deformedSplit = split;
        return Blendshapes.Acquire(_content, (variant, split));
    }
    //what was requested last, so later uploads can prepare it on their own thread
    private volatile int _deformedVariant;
    private volatile bool _deformedSplit;

    /// <summary>
    /// Raised on the main thread
    /// </summary>
    public event Action MeshChanged = () => { };

    /// <summary>
    /// Everything that comes from one upload
    /// </summary>
    private class Content : ISurfaceSource
    {
        public readonly Rid Mesh;
        public Content(Rid mesh) => Mesh = mesh;
        public Transform3D[] Skin = [];
        public bool HasStackedSurfaces;
        public Aabb Aabb;
        //per surface, needed to rebuild them for the variant and layer meshes
        public readonly List<RenderingServer.ArrayFormat> Formats = new();
        public readonly List<RenderingServer.PrimitiveType> Primitives = new();
        /// <summary>
        /// Arrays of each surface with only the vertices it uses, or null, see KeepsArrays
        /// </summary>
        public Array[] Surfaces;
        /// <summary>
        /// See GetLayerMesh
        /// </summary>
        public readonly Dictionary<(MeshVariant variant, int surface), Rid> Layers = new();

        public MeshBlendshapes Blendshapes;
        /// <summary>
        /// The first vertex of each surface in the uploaded mesh. Only set with blendshapes
        /// </summary>
        public int[] SurfaceStarts;

        int ISurfaceSource.GetSurfaceCount(bool split) => split ? Formats.Count : Mathf.Min(Formats.Count, MaxSurfaces);
        (Array, RenderingServer.ArrayFormat, RenderingServer.PrimitiveType, Func<int, int>) ISurfaceSource.GetSurface(int surface, MeshVariant variant)
        {
            var arrays = Surfaces[surface];
            var start = SurfaceStarts[surface];
            var indices = arrays[(int)global::Godot.Mesh.ArrayType.Index].AsInt32Array();
            if (BuildVariantSurface(variant, arrays, Formats[surface], Primitives[surface], indices) is not { } built)
                return (arrays, Formats[surface], Primitives[surface], i => start + i);
            //every corner of the variant's triangles is a vertex of its own, and points become quads
            Func<int, int> sources = variant is MeshVariant.Billboard ? i => start + indices[i / 4] : i => start + indices[i];
            return (built.arrays, built.format, RenderingServer.PrimitiveType.Triangles, sources);
        }

        public Array GetSurface(int surface) => Surfaces is null ? RenderingServer.MeshSurfaceGetArrays(Mesh, surface) : Surfaces[surface];

        public void Free()
        {
            Blendshapes?.Free();
            if (Mesh != new Rid()) RenderingServer.FreeRid(Mesh);
            foreach (var layer in Layers.Values) RenderingServer.FreeRid(layer);
        }
    }
    public interface ISurfaceSource
    {
        /// <param name="split">Godot's limit doesn't apply if each surface gets a mesh of its own</param>
        int GetSurfaceCount(bool split);
        /// <summary>
        /// A surface of a mesh variant, and for each of its vertices the one of the uploaded mesh it comes from
        /// </summary>
        (Array arrays, RenderingServer.ArrayFormat format, RenderingServer.PrimitiveType primitive, Func<int, int> sources) GetSurface(int surface, MeshVariant variant);
    }
    private Content _content = new(RenderingServer.MeshCreate());

    //uploads happen on another thread. the new mesh is built completely before it replaces the old one between two frames,
    //otherwise frames in between would show it half done
    private Content _uploaded;
    private volatile bool _unloaded;
    private static readonly ConcurrentQueue<MeshAsset> Changed = new();

    /// <summary>
    /// Switches to the meshes that were uploaded since the last frame. Main thread only
    /// </summary>
    public static void ApplyUploads()
    {
        while (Changed.TryDequeue(out var asset)) asset.Apply();
    }
    private void Apply()
    {
        if (Interlocked.Exchange(ref _uploaded, null) is { } uploaded)
        {
            var old = _content;
            _content = uploaded;
            foreach (var (variant, mesh) in _variantMeshes) BuildVariantMesh(variant, mesh);
            if (!_unloaded) MeshChanged.Invoke();
            old.Free(); //nothing uses it anymore
        }
        if (_unloaded) Free();
    }

    public static MeshAsset Create() => new();

    public void Cleanup()
    {
        _unloaded = true;
        Changed.Enqueue(this);
    }
    public void Free()
    {
        if (AssetID == new Rid()) return;
        _content.Free();
        foreach (var mesh in _variantMeshes.Values) RenderingServer.FreeRid(mesh);
        _variantMeshes.Clear();
        _content = new Content(default);
    }

    private readonly Dictionary<MeshVariant, Rid> _variantMeshes = new();

    /// <summary>
    /// The mesh to render for a mesh variant, which stands in for a unity geometry shader (see MeshVariant).
    /// Variant meshes are built from the uploaded surfaces the first time they're requested, and rebuilt whenever the
    /// mesh is uploaded again
    /// </summary>
    public Rid GetVariantMesh(MeshVariant variant)
    {
        if (variant is MeshVariant.Default) return AssetID;
        if (!_variantMeshes.TryGetValue(variant, out var mesh))
        {
            mesh = RenderingServer.MeshCreate();
            _variantMeshes[variant] = mesh;
            BuildVariantMesh(variant, mesh);
        }
        return mesh;
    }

    /// <summary>
    /// Godot's limit. The layer meshes of GetLayerMesh aren't affected by it
    /// </summary>
    public const int MaxSurfaces = 256;
    public Aabb Bounds => _content?.Aabb ?? new Aabb();
    /// <summary>
    /// Whether to keep the arrays in memory, so GetLayerMesh doesn't have to read them back from the graphics card. UI is small
    /// and uploaded again whenever it changes, and avatars often have several transparent surfaces
    /// </summary>
    private static bool KeepsArrays(int surfaces, int vertices, bool skinned) => surfaces > 1 && (vertices <= 16384 || skinned) || surfaces > MaxSurfaces;
    //the variant that layers were requested for (as int, -1 for none), so later uploads can prepare them on their own thread
    private volatile int _layerVariant = -1;

    /// <summary>
    /// A mesh with only one of the surfaces, for renderers that have to draw them in order (see MeshInstance). Only valid
    /// until the mesh is uploaded again. Main thread only
    /// </summary>
    public Rid GetLayerMesh(MeshVariant variant, int surface)
    {
        _layerVariant = (int)variant;
        return GetLayerMesh(_content, variant, surface);
    }
    private static Rid GetLayerMesh(Content content, MeshVariant variant, int surface)
    {
        if (content.Layers.TryGetValue((variant, surface), out var mesh)) return mesh;
        content.Layers[(variant, surface)] = mesh = RenderingServer.MeshCreate();
        if (surface >= 0 && surface < content.Formats.Count) AddVariantSurface(content, variant, mesh, surface);
        RenderingServer.MeshSetCustomAabb(mesh, content.Aabb);
        return mesh;
    }

    /// <summary>
    /// Copies a surface's vertices out of the arrays that all surfaces share
    /// </summary>
    private static Array[] SplitSurfaces(Array arrays, List<int[]> surfaces, RenderingServer.ArrayFormat format)
    {
        //converted once here, every access through godot's array copies all of it
        var parts = new List<(int type, Func<int, int, Variant> slice)>();
        for (var i = 0; i < (int)Mesh.ArrayType.Max; i++)
        {
            var type = (Mesh.ArrayType)i;
            var value = arrays[i];
            if (type is Mesh.ArrayType.Index || value.VariantType is Variant.Type.Nil) continue;
            var stride = type switch
            {
                Mesh.ArrayType.Tangent => 4,
                Mesh.ArrayType.Bones or Mesh.ArrayType.Weights => format.HasFlag(RenderingServer.ArrayFormat.FlagUse8BoneWeights) ? 8 : 4,
                >= Mesh.ArrayType.Custom0 and <= Mesh.ArrayType.Custom3 => CustomStride(format, (int)(type - Mesh.ArrayType.Custom0)),
                _ => 1,
            };
            switch (value.VariantType)
            {
                case Variant.Type.PackedVector3Array: { var data = value.AsVector3Array(); parts.Add((i, (start, count) => data.AsSpan(start, count).ToArray())); break; }
                case Variant.Type.PackedVector2Array: { var data = value.AsVector2Array(); parts.Add((i, (start, count) => data.AsSpan(start, count).ToArray())); break; }
                case Variant.Type.PackedColorArray: { var data = value.AsColorArray(); parts.Add((i, (start, count) => data.AsSpan(start, count).ToArray())); break; }
                case Variant.Type.PackedInt32Array: { var data = value.AsInt32Array(); parts.Add((i, (start, count) => data.AsSpan(start * stride, count * stride).ToArray())); break; }
                default: { var data = value.AsFloat32Array(); parts.Add((i, (start, count) => data.AsSpan(start * stride, count * stride).ToArray())); break; }
            }
        }
        return surfaces.Select(indices =>
        {
            //the vertices of a surface are next to each other in practice, so there's no need to look at each one
            var first = indices.Min();
            var count = indices.Max() - first + 1;
            var split = new Array();
            split.Resize((int)Mesh.ArrayType.Max);
            foreach (var (type, slice) in parts) split[type] = slice(first, count);
            split[(int)Mesh.ArrayType.Index] = indices.Select(i => i - first).ToArray();
            return split;
        }).ToArray();
    }

    /// <summary>
    /// Whether a triangle of one surface is also in another one
    /// </summary>
    private static bool HaveSameTriangle(List<int[]> surfaces, List<RenderingServer.PrimitiveType> types, IReadOnlyList<Vector3> positions)
    {
        if (surfaces.Count < 2) return false;
        var owners = new Dictionary<(Vector3, Vector3, Vector3), int>();
        for (var surface = 0; surface < surfaces.Count; surface++)
        {
            if (types[surface] is not RenderingServer.PrimitiveType.Triangles) continue;
            var indices = surfaces[surface];
            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                var (a, b, c) = (positions[indices[i]], positions[indices[i + 1]], positions[indices[i + 2]]);
                if (a == b || b == c || a == c) continue;
                //the corners can start anywhere
                var triangle = a < b && a < c ? (a, b, c) : b < c ? (b, c, a) : (c, a, b);
                if (!owners.TryAdd(triangle, surface) && owners[triangle] != surface) return true;
            }
        }
        return false;
    }

    private static void AddVariantSurface(Content content, MeshVariant variant, Rid mesh, int surface)
    {
        try
        {
            var arrays = content.GetSurface(surface);
            var format = content.Formats[surface];
            var primitive = content.Primitives[surface];
            var indices = arrays[(int)Mesh.ArrayType.Index].VariantType is Variant.Type.Nil
                ? null
                : arrays[(int)Mesh.ArrayType.Index].AsInt32Array();

            var built = BuildVariantSurface(variant, arrays, format, primitive, indices);
            //surfaces the variant doesn't apply to are copied as is
            if (built is null) SafeCalls.AddSurface(mesh, primitive, arrays, format);
            else SafeCalls.AddSurface(mesh, RenderingServer.PrimitiveType.Triangles, built.Value.arrays, built.Value.format);
        }
        catch (Exception e)
        {
            GD.Print($"{variant} mesh build error: {e}");
        }
    }

    private void BuildVariantMesh(MeshVariant variant, Rid mesh)
    {
        RenderingServer.MeshClear(mesh);
        for (var surface = 0; surface < Mathf.Min(SurfaceCount, MaxSurfaces); surface++) AddVariantSurface(_content, variant, mesh, surface);
        RenderingServer.MeshSetCustomAabb(mesh, _content.Aabb);
    }

    /// <summary>
    /// Builds a triangle surface for the mesh variant, or null if the variant doesn't apply to it
    /// </summary>
    public static (Array arrays, RenderingServer.ArrayFormat format)? BuildVariantSurface(MeshVariant variant, Array arrays,
        RenderingServer.ArrayFormat format, RenderingServer.PrimitiveType primitive, int[] indices) => variant switch
    {
        MeshVariant.Barycentric => BuildBarycentricSurface(arrays, format, primitive, indices),
        MeshVariant.Billboard => BuildBillboardSurface(arrays, format, primitive, indices),
        _ => null,
    };

    /// <summary>
    /// Every triangle gets its own vertices, with a one hot barycentric coordinate ((1,0,0), (0,1,0), (0,0,1) for the
    /// triangle's corners, in index order) in CUSTOM3.xyz (CUSTOM3.w = 0, so no raw normal/tangent flags).
    /// Used by the Wireframe shaders
    /// </summary>
    private static (Array arrays, RenderingServer.ArrayFormat format)? BuildBarycentricSurface(Array arrays,
        RenderingServer.ArrayFormat format, RenderingServer.PrimitiveType primitive, int[] indices)
    {
        if (primitive is not RenderingServer.PrimitiveType.Triangles || indices is null) return null;

        var expanded = ExpandArrays(arrays, format, indices, true);
        var barycentrics = new float[indices.Length * 4];
        for (var i = 0; i < indices.Length; i++) barycentrics[i * 4 + i % 3] = 1f;
        expanded[(int)Mesh.ArrayType.Custom0 + FlagsChannel] = barycentrics;

        return (expanded, WithCustomFormat(format, FlagsChannel, RenderingServer.ArrayCustomFormat.RgbaFloat));
    }

    /// <summary>
    /// Every point becomes a quad of 4 vertices with the point's data (corners in the order (-1,-1), (1,-1), (1,1),
    /// (-1,1), readable as VERTEX_ID % 4), which the shader expands to face the camera.
    /// Used by BillboardUnlit, which in unity uses a geometry shader that turns each point into a quad
    /// </summary>
    private static (Array arrays, RenderingServer.ArrayFormat format)? BuildBillboardSurface(Array arrays,
        RenderingServer.ArrayFormat format, RenderingServer.PrimitiveType primitive, int[] indices)
    {
        if (primitive is not RenderingServer.PrimitiveType.Points) return null;

        var vertexCount = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array().Length;
        var points = indices ?? Enumerable.Range(0, vertexCount).ToArray();
        var corners = new int[points.Length * 4];
        for (var i = 0; i < corners.Length; i++) corners[i] = points[i / 4];

        //bones are dropped, billboards are never skinned
        var expanded = ExpandArrays(arrays, format, corners, false);

        //clockwise (godot's front face) as seen from the camera: (-1,-1), (-1,1), (1,1) and (-1,-1), (1,1), (1,-1)
        var quadIndices = new int[points.Length * 6];
        for (var i = 0; i < points.Length; i++)
        {
            var b = i * 4;
            quadIndices[i * 6 + 0] = b + 0;
            quadIndices[i * 6 + 1] = b + 3;
            quadIndices[i * 6 + 2] = b + 2;
            quadIndices[i * 6 + 3] = b + 0;
            quadIndices[i * 6 + 4] = b + 2;
            quadIndices[i * 6 + 5] = b + 1;
        }
        expanded[(int)Mesh.ArrayType.Index] = quadIndices;

        return (expanded, format & ~(RenderingServer.ArrayFormat.FormatBones | RenderingServer.ArrayFormat.FormatWeights | RenderingServer.ArrayFormat.FlagUse8BoneWeights));
    }

    /// <summary>
    /// De-indexes every vertex attribute of a surface (vertex i of the result is source vertex indices[i])
    /// </summary>
    private static Array ExpandArrays(Array arrays, RenderingServer.ArrayFormat format, int[] indices, bool bones)
    {
        var expanded = new Array();
        expanded.Resize((int)Mesh.ArrayType.Max);

        Variant Get(Mesh.ArrayType type) => arrays[(int)type];
        bool Has(Mesh.ArrayType type) => Get(type).VariantType is not Variant.Type.Nil;

        if (Has(Mesh.ArrayType.Vertex)) expanded[(int)Mesh.ArrayType.Vertex] = Expand(Get(Mesh.ArrayType.Vertex).AsVector3Array(), indices, 1);
        if (Has(Mesh.ArrayType.Normal)) expanded[(int)Mesh.ArrayType.Normal] = Expand(Get(Mesh.ArrayType.Normal).AsVector3Array(), indices, 1);
        if (Has(Mesh.ArrayType.Tangent)) expanded[(int)Mesh.ArrayType.Tangent] = Expand(Get(Mesh.ArrayType.Tangent).AsFloat32Array(), indices, 4);
        if (Has(Mesh.ArrayType.Color)) expanded[(int)Mesh.ArrayType.Color] = Expand(Get(Mesh.ArrayType.Color).AsColorArray(), indices, 1);
        if (Has(Mesh.ArrayType.TexUV)) expanded[(int)Mesh.ArrayType.TexUV] = Expand(Get(Mesh.ArrayType.TexUV).AsVector2Array(), indices, 1);
        if (Has(Mesh.ArrayType.TexUV2)) expanded[(int)Mesh.ArrayType.TexUV2] = Expand(Get(Mesh.ArrayType.TexUV2).AsVector2Array(), indices, 1);
        for (var channel = 0; channel < 4; channel++)
        {
            var customType = Mesh.ArrayType.Custom0 + channel;
            if (!Has(customType)) continue;
            expanded[(int)customType] = Expand(Get(customType).AsFloat32Array(), indices, CustomStride(format, channel));
        }
        if (bones && Has(Mesh.ArrayType.Bones) && Has(Mesh.ArrayType.Weights))
        {
            var boneStride = format.HasFlag(RenderingServer.ArrayFormat.FlagUse8BoneWeights) ? 8 : 4;
            expanded[(int)Mesh.ArrayType.Bones] = Expand(Get(Mesh.ArrayType.Bones).AsInt32Array(), indices, boneStride);
            expanded[(int)Mesh.ArrayType.Weights] = Expand(Get(Mesh.ArrayType.Weights).AsFloat32Array(), indices, boneStride);
        }
        return expanded;
    }

    //custom channel layout (see WRITING_SHADERS.md): CUSTOM0.xy = unity UV2, CUSTOM1.xy = unity UV3,
    //CUSTOM2 = uncompressed tangent, CUSTOM3.xyz = uncompressed normal (in unity space) and CUSTOM3.w = flags saying which
    //of those are there. godot always stores normals and tangents octahedral compressed (normalized, tangents keep only a
    //sign), which destroys them when they're used as generic data (text keeps dilate/outline in the normal, billboards
    //their size/rotation, UI_CircleSegment its border color in the tangent), so those meshes get uncompressed copies.
    //the barycentric variant mesh replaces CUSTOM3 with barycentrics (and no flags)
    private const int UV2Channel = 0;
    private const int UV3Channel = 1;
    private const int RawTangentChannel = 2;
    private const int FlagsChannel = 3;
    private const int RawNormalFlag = 1;
    private const int RawTangentFlag = 2;

    private static int CustomShift(int channel) =>
        (int)RenderingServer.ArrayFormat.FormatCustomBase + channel * (int)RenderingServer.ArrayFormat.FormatCustomBits;

    /// <summary>
    /// Format flags for a float custom channel (godot reads them back as float arrays)
    /// </summary>
    private static RenderingServer.ArrayFormat CustomFormat(int channel, RenderingServer.ArrayCustomFormat customFormat) =>
        (RenderingServer.ArrayFormat)((long)RenderingServer.ArrayFormat.FormatCustom0 << channel) |
        (RenderingServer.ArrayFormat)((long)customFormat << CustomShift(channel));

    /// <summary>
    /// Replaces a custom channel's format in existing format flags
    /// </summary>
    private static RenderingServer.ArrayFormat WithCustomFormat(RenderingServer.ArrayFormat format, int channel, RenderingServer.ArrayCustomFormat customFormat)
    {
        var mask = (long)RenderingServer.ArrayFormat.FormatCustomMask << CustomShift(channel);
        return (RenderingServer.ArrayFormat)((long)format & ~mask) | CustomFormat(channel, customFormat);
    }

    private static int CustomStride(RenderingServer.ArrayFormat format, int channel)
    {
        var customFormat = (RenderingServer.ArrayCustomFormat)(((long)format >> CustomShift(channel)) & (long)RenderingServer.ArrayFormat.FormatCustomMask);
        return customFormat switch
        {
            RenderingServer.ArrayCustomFormat.RFloat => 1,
            RenderingServer.ArrayCustomFormat.RgFloat => 2,
            RenderingServer.ArrayCustomFormat.RgbFloat => 3,
            _ => 4,
        };
    }
    /// <summary>
    /// Converts unity tangents (x, y, z, w per vertex) to the array godot expects. The X axis is flipped like for positions and
    /// normals, and since mirroring also turns cross(normal, tangent) around, so is the bitangent sign in w
    /// </summary>
    public static float[] ConvertTangents(float[] tangents)
    {
        var converted = new float[tangents.Length];
        for (var i = 0; i + 3 < tangents.Length; i += 4)
        {
            converted[i + 0] = -tangents[i + 0];
            converted[i + 1] = tangents[i + 1];
            converted[i + 2] = tangents[i + 2];
            converted[i + 3] = -tangents[i + 3];
        }
        return converted;
    }
    /// <summary>
    /// Whether a tangent survives godot's octahedral compression (unit length xyz, w = +-1)
    /// </summary>
    private static bool IsUnitTangent(Vector4 tangent) =>
        Mathf.Abs(new Vector3(tangent.X, tangent.Y, tangent.Z).Length() - 1f) < 0.01f && Mathf.IsEqualApprox(Mathf.Abs(tangent.W), 1f);
    /// <summary>
    /// Whether a normal survives godot's octahedral compression (unit length)
    /// </summary>
    private static bool IsUnitNormal(Vector3 normal) => Mathf.Abs(normal.Length() - 1f) < 0.01f;

    /// <summary>
    /// De-indexes a vertex attribute array with stride elements per vertex
    /// </summary>
    private static T[] Expand<T>(T[] source, int[] indices, int stride)
    {
        var result = new T[indices.Length * stride];
        for (var i = 0; i < indices.Length; i++)
        {
            var sourceIndex = indices[i] * stride;
            if (sourceIndex + stride > source.Length) continue;
            System.Array.Copy(source, sourceIndex, result, i * stride, stride);
        }
        return result;
    }

    public void Upload(MeshUploadData meshUploadData) =>
        Upload(meshUploadData, meshUploadData.buffer.IsEmpty ? null : SharedMemoryAccessor.Instance.AccessSlice(meshUploadData.buffer));
    public void Upload(MeshUploadData meshUploadData, IBackingMemoryBuffer data)
    {
        var content = new Content(RenderingServer.MeshCreate());

        try
        {
            var meshBuffer = new MeshBuffer(meshUploadData) { Data = data };

            if (meshBuffer.SubmeshCount == 0)
            {
                //GD.Print("mesh with no submeshes, skipping to end");
                goto end;
            }

            var span = meshBuffer.GetRawVertexBufferData();
            if (span.IsEmpty) goto end; //without vertices nothing is drawn, whatever the submeshes say
            BinaryReader vertReader;
            unsafe
            {
                fixed (byte* ptr = span)
                    vertReader = new BinaryReader(new UnmanagedMemoryStream(ptr, span.Length));
            }

            var vertCount = meshUploadData.vertexCount;
            var boneWeightCount = meshUploadData.boneWeightCount;
            var boneCount = meshUploadData.boneCount;

            //ignore the upload hint, it's a dirty liar
            var usesPosition = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.Position);
            var usesNormal = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.Normal);
            var usesTangent = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.Tangent);
            var usesColor = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.Color);
            var usesUV0 = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.UV0);
            var usesUV1 = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.UV1);
            var usesUV2 = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.UV2);
            var usesUV3 = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.UV3);
            var usesUV4 = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.UV4);
            var usesUV5 = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.UV5);
            var usesUV6 = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.UV6);
            var usesUV7 = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.UV7);
            var usesBones = boneWeightCount > 0;

            //var usesBoneWeights = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.BoneWeights);
            //var usesBoneIndices = meshUploadData.vertexAttributes.Any(i => i.attribute is VertexAttributeType.BoneIndicies);

            //GD.Print($"vertCount {vertCount} boneWeightCount {boneWeightCount} boneCount {boneCount}");
            //GD.Print($"---\npos: {usesPosition} normal: {usesNormal} tangent: {usesTangent} color: {usesColor}\nuv0: {usesUV0} uv1: {usesUV1} uv2: {usesUV2} uv3: {usesUV3} uv4: {usesUV4} uv5: {usesUV5} uv6: {usesUV6} uv7 {usesUV7}\nweights: {usesBoneWeights} indices: {usesBoneIndices}");

            var positionList = new List<Vector3>(usesPosition ? vertCount : 0);
            var normalList = new List<Vector3>(usesNormal ? vertCount : 0);
            var tangentList = new List<Vector4>(usesTangent ? vertCount : 0);
            var colorList = new List<Color>(usesColor ? vertCount : 0);
            var uv0List = new List<Vector2>(usesUV0 ? vertCount : 0);
            var uv1List = new List<Vector2>(usesUV1 ? vertCount : 0);
            var uv2List = new List<Vector2>(usesUV2 ? vertCount : 0);
            var uv3List = new List<Vector2>(usesUV3 ? vertCount : 0);
            var uv4List = new List<Vector2>(usesUV4 ? vertCount : 0);
            var uv5List = new List<Vector2>(usesUV5 ? vertCount : 0);
            var uv6List = new List<Vector2>(usesUV6 ? vertCount : 0);
            var uv7List = new List<Vector2>(usesUV7 ? vertCount : 0);
            List<Vector2>[] uvLists = [uv0List, uv1List, uv2List, uv3List, uv4List, uv5List, uv6List, uv7List];

            var weightList = new List<float>(usesBones ? vertCount * 8 : 0);
            var boneIndexList = new List<int>(usesBones ? vertCount * 8 : 0);

            //every vertex can have a different number of weights
            var boneCounts = usesBones ? meshBuffer.GetBoneCountsBuffer() : default;
            var use8Bones = false;
            foreach (var weights in boneCounts) use8Bones |= weights > 4;

            var vertexActions = new List<Action>();

            #region myEyesHurt

            foreach (var attribute in meshUploadData.vertexAttributes)
            {
                var type = attribute.attribute;
                var format = attribute.format;
                var size = attribute.Size;
                var dimension = attribute.dimensions;
                var used = 0;
                switch (type)
                {
                    case VertexAttributeType.Position:
                    {
                        if (format is VertexAttributeFormat.Float32)
                        {
                            vertexActions.Add(() => positionList.Add(new Vector3(-vertReader.ReadSingle(),
                                vertReader.ReadSingle(), vertReader.ReadSingle())));
                            used = sizeof(float) * 3;
                        }
                        else if (format is VertexAttributeFormat.Half16)
                        {
                            vertexActions.Add(() => positionList.Add(new Vector3(-(float)vertReader.ReadHalf(),
                                (float)vertReader.ReadHalf(), (float)vertReader.ReadHalf())));
                            used = 2 * 3; //sizeof(Half) * 3
                        }
                        else vertexActions.Add(() => positionList.Add(Vector3.Zero));

                        break;
                    }
                    case VertexAttributeType.Normal:
                    {
                        //frooxengine supposedly supports 2d normals but thats a big fat TODO
                        if (dimension is 3)
                        {
                            if (format is VertexAttributeFormat.Float32)
                            {
                                vertexActions.Add(() => normalList.Add(new Vector3(-vertReader.ReadSingle(),
                                    vertReader.ReadSingle(), vertReader.ReadSingle())));
                                used = sizeof(float) * 3;
                            }
                            else if (format is VertexAttributeFormat.Half16)
                            {
                                vertexActions.Add(() => normalList.Add(new Vector3(-(float)vertReader.ReadHalf(),
                                    (float)vertReader.ReadHalf(), (float)vertReader.ReadHalf())));
                                used = 2 * 3; //sizeof(Half) * 3
                            }
                            else vertexActions.Add(() => normalList.Add(Vector3.Zero));
                        }
                        else vertexActions.Add(() => normalList.Add(Vector3.Zero));

                        break;
                    }
                    case VertexAttributeType.Tangent:
                    {
                        //todo: do tangents need to somehow be flipped on the x axis?
                        if (dimension is 4)
                        {
                            if (format is VertexAttributeFormat.Float32)
                            {
                                vertexActions.Add(() => tangentList.Add(new Vector4(vertReader.ReadSingle(),
                                    vertReader.ReadSingle(), vertReader.ReadSingle(), vertReader.ReadSingle())));
                                used = sizeof(float) * 4;
                            }
                            else if (format is VertexAttributeFormat.Half16)
                            {
                                vertexActions.Add(() =>
                                    tangentList.Add(new Vector4((float)vertReader.ReadHalf(),
                                        (float)vertReader.ReadHalf(), (float)vertReader.ReadHalf(),
                                        (float)vertReader.ReadHalf())));
                                used = 2 * 4; //sizeof(Half) * 4
                            }
                            else if (format is VertexAttributeFormat.UNorm8)
                            {
                                float Read() => Mathf.Remap(vertReader.ReadByte(), byte.MinValue, byte.MaxValue, -1f,
                                    1f);

                                vertexActions.Add(() => tangentList.Add(new Vector4(Read(), Read(), Read(), Read())));
                                used = 4;
                            }
                            else vertexActions.Add(() => tangentList.Add(Vector4.Zero));
                        }
                        else vertexActions.Add(() => tangentList.Add(Vector4.Zero));

                        break;
                    }
                    case VertexAttributeType.Color:
                    {
                        if (dimension is 4)
                        {
                            if (format is VertexAttributeFormat.Float32)
                            {
                                vertexActions.Add(() => colorList.Add(new Color(vertReader.ReadSingle(),
                                    vertReader.ReadSingle(), vertReader.ReadSingle(), vertReader.ReadSingle())));
                                used = sizeof(float) * 4;
                            }
                            else if (format is VertexAttributeFormat.Half16)
                            {
                                vertexActions.Add(() =>
                                    colorList.Add(new Color((float)vertReader.ReadHalf(), (float)vertReader.ReadHalf(),
                                        (float)vertReader.ReadHalf(), (float)vertReader.ReadHalf())));
                                used = 2 * 4; //sizeof(Half) * 4
                            }
                            else if (format is VertexAttributeFormat.UNorm8)
                            {
                                vertexActions.Add(() => colorList.Add(Color.Color8(vertReader.ReadByte(),
                                    vertReader.ReadByte(), vertReader.ReadByte(), vertReader.ReadByte())));
                                used = 4;
                            }
                            else vertexActions.Add(() => colorList.Add(Colors.White));
                        }
                        else vertexActions.Add(() => colorList.Add(Colors.White));

                        break;
                    }
                    case VertexAttributeType.UV0:
                    case VertexAttributeType.UV1:
                    case VertexAttributeType.UV2:
                    case VertexAttributeType.UV3:
                    case VertexAttributeType.UV4:
                    case VertexAttributeType.UV5:
                    case VertexAttributeType.UV6:
                    case VertexAttributeType.UV7:
                    {
                        var index = (int)type - (int)VertexAttributeType.UV0;
                        var list = uvLists[index];
                        if (dimension >= 2)
                        {
                            if (format is VertexAttributeFormat.Float32)
                            {
                                vertexActions.Add(() =>
                                    list.Add(new Vector2(vertReader.ReadSingle(), vertReader.ReadSingle())));
                                used = sizeof(float) * 2;
                            }
                            else if (format is VertexAttributeFormat.Half16)
                            {
                                vertexActions.Add(() =>
                                    list.Add(new Vector2((float)vertReader.ReadHalf(), (float)vertReader.ReadHalf())));
                                used = 2 * 2; //sizeof(Half) * 2
                            }
                            else if (format is VertexAttributeFormat.UNorm8)
                            {
                                float Read() =>
                                    Mathf.Remap(vertReader.ReadByte(), byte.MinValue, byte.MaxValue, 0f, 1f);

                                vertexActions.Add(() => list.Add(new Vector2(Read(), Read())));
                                used = 2;
                            }
                            else if (format is VertexAttributeFormat.UNorm16)
                            {
                                float Read() => Mathf.Remap(vertReader.ReadUInt16(), ushort.MinValue, ushort.MaxValue,
                                    0f, 1f);

                                vertexActions.Add(() => list.Add(new Vector2(Read(), Read())));
                                used = sizeof(ushort) * 2;
                            }
                            else vertexActions.Add(() => list.Add(Vector2.Zero));
                        }
                        else vertexActions.Add(() => list.Add(Vector2.Zero));

                        break;
                    }
                    /*
                    case VertexAttributeType.BoneWeights:
                    {
                        if (dimension > 4) use8Bones = true;
                        if (format is not (VertexAttributeFormat.Float32 or VertexAttributeFormat.Half16 or VertexAttributeFormat.UNorm8 or VertexAttributeFormat.UNorm16))
                        {
                            vertexActions.Add(use8Bones ? () => weightList.AddRange(0, 0, 0, 0, 0, 0, 0, 0) : () => weightList.AddRange(0, 0, 0, 0));
                            break;
                        }
                        Func<float> readMethod = format switch
                        {
                            VertexAttributeFormat.Float32 => () => vertReader.ReadSingle(),
                            VertexAttributeFormat.Half16 => () => (float)vertReader.ReadHalf(),
                            VertexAttributeFormat.UNorm8 => () => Mathf.Remap(vertReader.ReadByte(), byte.MinValue, byte.MaxValue, 0f, 1f),
                            VertexAttributeFormat.UNorm16 => () => Mathf.Remap(vertReader.ReadUInt16(), ushort.MinValue, ushort.MaxValue, 0f, 1f),
                            _ => throw new ArgumentOutOfRangeException(), //should never happen
                        };

                        var maxCount = use8Bones ? 8 : 4;
                        var toRead = Mathf.Min(maxCount, dimension);

                        used = toRead * format switch
                        {
                            VertexAttributeFormat.Float32 => 4,
                            VertexAttributeFormat.Half16 => 2,
                            VertexAttributeFormat.UNorm8 => 1,
                            VertexAttributeFormat.UNorm16 => 2,
                        };
                        vertexActions.Add(() => weightList.AddRange(Enumerable.Range(0, toRead).Select(_ => readMethod.Invoke())));
                        if (toRead < maxCount)
                        {
                            var bufferCount = maxCount - toRead;
                            vertexActions.Add(() => weightList.AddRange(Enumerable.Range(0, bufferCount).Select(_ => 0f)));
                        }
                        break;
                    }
                    case VertexAttributeType.BoneIndicies:
                    {
                        if (dimension > 4) use8Bones = true;
                        if (format is not
                            (VertexAttributeFormat.SInt8 or
                            VertexAttributeFormat.SInt16 or
                            VertexAttributeFormat.SInt32 or
                            VertexAttributeFormat.UInt8 or
                            VertexAttributeFormat.UInt16 or
                            VertexAttributeFormat.UInt32))
                        {
                            vertexActions.Add(use8Bones ? () => boneIndexList.AddRange(-1, -1, -1, -1, -1, -1, -1, -1) : () => boneIndexList.AddRange(-1, -1, -1, -1));
                            break;
                        }
                        Func<int> readMethod = format switch
                        {
                            VertexAttributeFormat.SInt8 => () => vertReader.ReadSByte(),
                            VertexAttributeFormat.SInt16 => () => vertReader.ReadInt16(),
                            VertexAttributeFormat.SInt32 => () => vertReader.ReadInt32(),
                            VertexAttributeFormat.UInt8 => () => vertReader.ReadByte(),
                            VertexAttributeFormat.UInt16 => () => vertReader.ReadUInt16(),
                            VertexAttributeFormat.UInt32 => () => (int)vertReader.ReadUInt32(), //TODO is this correct?
                            _ => throw new ArgumentOutOfRangeException(), //should never happen
                        };

                        var maxCount = use8Bones ? 8 : 4;
                        var toRead = Mathf.Min(maxCount, dimension);

                        used = toRead * format switch
                        {
                            VertexAttributeFormat.SInt8 => 1,
                            VertexAttributeFormat.SInt16 => 2,
                            VertexAttributeFormat.SInt32 => 4,
                            VertexAttributeFormat.UInt8 => 1,
                            VertexAttributeFormat.UInt16 => 2,
                            VertexAttributeFormat.UInt32 => 4,
                            _ => throw new ArgumentOutOfRangeException()
                        };
                        vertexActions.Add(() => boneIndexList.AddRange(Enumerable.Range(0, toRead).Select(_ => readMethod.Invoke())));
                        if (toRead < maxCount)
                        {
                            var bufferCount = maxCount - toRead;
                            vertexActions.Add(() => boneIndexList.AddRange(Enumerable.Range(0, bufferCount).Select(_ => -1)));
                        }
                        break;
                    }
                    */
                }

                if (used > size)
                    throw new Exception($"Used bytes are larger than actual size. Used: {used} Size: {size}");
                if (used < size)
                {
                    //if we don't use up the entirety of the size of the attribute, we need to account for it here
                    var toRead = size - used;
                    Action method = toRead switch
                    {
                        1 => () => vertReader.ReadByte(),
                        2 => () => vertReader.ReadInt16(),
                        4 => () => vertReader.ReadInt32(),
                        _ => () =>
                        {
                            for (var i = 0; i < toRead; i++) vertReader.ReadByte();
                        },
                    };
                    vertexActions.Add(method);
                }
            }

            #endregion

            for (var i = 0; i < vertCount; i++)
                foreach (var action in vertexActions)
                    action.Invoke();

            if (usesBones)
            {
                var weightBuffer = meshBuffer.GetBoneWeightsBuffer();
                var count = use8Bones ? 8 : 4;
                var next = 0;
                foreach (var weights in boneCounts)
                {
                    for (var i = 0; i < count; i++)
                    {
                        weightList.Add(i < weights ? weightBuffer[next + i].weight : 0f);
                        boneIndexList.Add(i < weights ? weightBuffer[next + i].boneIndex : 0);
                    }
                    next += weights;
                }
            }

            vertReader.Dispose();

            int[] indexBuffer;
            if (meshBuffer.IndexBufferFormat is IndexBufferFormat.UInt16)
            {
                //uint16
                var buffer = meshBuffer.GetIndexBufferUInt16();
                indexBuffer = new int[buffer.Length];
                for (var index = 0; index < buffer.Length; index++) indexBuffer[index] = buffer[index];
            }
            else
            {
                //uint32
                var buffer = meshBuffer.GetIndexBufferUInt32();
                indexBuffer = new int[buffer.Length];
                for (var index = 0; index < buffer.Length; index++) indexBuffer[index] = (int)buffer[index];
            }

            var indexList = new List<int[]>();
            var typeList = new List<RenderingServer.PrimitiveType>();

            if (meshBuffer.Submeshes is not null)
            {
                foreach (var submesh in meshBuffer.Submeshes)
                {
                    indexList.Add(submesh.indexCount > 0
                        ? indexBuffer.Skip(submesh.indexStart).Take(submesh.indexCount).ToArray()
                        : [0, 0, 0]);
                    typeList.Add(submesh.topology.ToGodot());
                }
            }

            var baseArray = new Array();
            baseArray.Resize((int)Mesh.ArrayType.Max);

            var form = RenderingServer.ArrayFormat.FlagFormatCurrentVersion;

            if (usesPosition)
            {
                form |= RenderingServer.ArrayFormat.FormatVertex;
                baseArray[(int)Mesh.ArrayType.Vertex] = positionList.ToArray();
            }

            if (usesNormal)
            {
                form |= RenderingServer.ArrayFormat.FormatNormal;
                baseArray[(int)Mesh.ArrayType.Normal] = normalList.ToArray();
            }

            if (usesTangent)
            {
                form |= RenderingServer.ArrayFormat.FormatTangent;
                baseArray[(int)Mesh.ArrayType.Tangent] =
                    ConvertTangents(tangentList.SelectMany(i => new[] { i.X, i.Y, i.Z, i.W }).ToArray());
            }

            if (usesColor)
            {
                form |= RenderingServer.ArrayFormat.FormatColor;
                baseArray[(int)Mesh.ArrayType.Color] = colorList.ToArray();
            }

            if (usesUV0)
            {
                form |= RenderingServer.ArrayFormat.FormatTexUV;
                baseArray[(int)Mesh.ArrayType.TexUV] = uv0List.ToArray();
            }

            if (usesUV1)
            {
                form |= RenderingServer.ArrayFormat.FormatTexUV2;
                baseArray[(int)Mesh.ArrayType.TexUV2] = uv1List.ToArray();
            }

            if (usesUV2)
            {
                form |= CustomFormat(UV2Channel, RenderingServer.ArrayCustomFormat.RgFloat);
                baseArray[(int)Mesh.ArrayType.Custom0 + UV2Channel] = uv2List.SelectMany(i => new[] { i.X, i.Y }).ToArray();
            }

            if (usesUV3)
            {
                form |= CustomFormat(UV3Channel, RenderingServer.ArrayCustomFormat.RgFloat);
                baseArray[(int)Mesh.ArrayType.Custom0 + UV3Channel] = uv3List.SelectMany(i => new[] { i.X, i.Y }).ToArray();
            }

            //uncompressed normal/tangent copies for meshes that use them as data, see the custom channel layout
            var rawNormals = usesNormal && normalList.Any(i => !IsUnitNormal(i));
            var rawTangents = usesTangent && (usesUV2 || usesUV3 || tangentList.Any(i => !IsUnitTangent(i)));
            if (rawTangents)
            {
                form |= CustomFormat(RawTangentChannel, RenderingServer.ArrayCustomFormat.RgbaFloat);
                baseArray[(int)Mesh.ArrayType.Custom0 + RawTangentChannel] = tangentList.SelectMany(i => new[] { i.X, i.Y, i.Z, i.W }).ToArray();
            }
            if (rawNormals || rawTangents)
            {
                var flags = (rawNormals ? RawNormalFlag : 0) | (rawTangents ? RawTangentFlag : 0);
                var flagsData = new float[vertCount * 4];
                for (var i = 0; i < vertCount; i++)
                {
                    if (rawNormals && i < normalList.Count)
                    {
                        //normalList is converted to godot space, the raw copy stays in unity space
                        flagsData[i * 4 + 0] = -normalList[i].X;
                        flagsData[i * 4 + 1] = normalList[i].Y;
                        flagsData[i * 4 + 2] = normalList[i].Z;
                    }
                    flagsData[i * 4 + 3] = flags;
                }
                form |= CustomFormat(FlagsChannel, RenderingServer.ArrayCustomFormat.RgbaFloat);
                baseArray[(int)Mesh.ArrayType.Custom0 + FlagsChannel] = flagsData;
            }

            //TODO: custom channels for UV4-7
            if (usesBones)
            {
                form |= RenderingServer.ArrayFormat.FormatBones;
                baseArray[(int)Mesh.ArrayType.Bones] = boneIndexList.ToArray();
                baseArray[(int)Mesh.ArrayType.Weights] = weightList.ToArray();
                if (use8Bones) form |= RenderingServer.ArrayFormat.FlagUse8BoneWeights;
            }

            //unity refuses these, and one of them shouldn't lose the whole mesh
            for (var i = 0; i < indexList.Count; i++)
                if (indexList[i].Length == 0 || indexList[i].Any(index => index < 0 || index >= vertCount))
                {
                    GD.Print($"Submesh {i} has no or invalid indices");
                    indexList[i] = new int[6]; //draws nothing, as triangles and as lines
                }

            content.HasStackedSurfaces = usesPosition && HaveSameTriangle(indexList, typeList, positionList);
            content.Blendshapes = usesPosition ? MeshBlendshapes.Read(meshBuffer) : null;
            if (KeepsArrays(indexList.Count, vertCount, boneCount > 0) || content.Blendshapes is not null)
                content.Surfaces = SplitSurfaces(baseArray, indexList, form);
            if (content.Blendshapes is not null) content.SurfaceStarts = indexList.Select(i => i.Min()).ToArray();

            for (var i = 0; i < indexList.Count; i++)
            {
                //for blendshapes the vertices have to be split up anyway, and surfaces without unused ones are faster
                var arr = content.Blendshapes is null ? baseArray.Duplicate() : content.Surfaces![i];
                if (content.Blendshapes is null) arr[(int)Mesh.ArrayType.Index] = indexList[i];
                var type = typeList[i];
                if (i < MaxSurfaces) SafeCalls.AddSurface(content.Mesh, type, arr, form);
                content.Formats.Add(form);
                content.Primitives.Add(type);
            }

            end:

            var bindPoses = meshBuffer.GetBindPosesBuffer<RenderMatrix4x4>();
            content.Skin = new Transform3D[bindPoses.Length];
            for (var i = 0; i < bindPoses.Length; i++) content.Skin[i] = bindPoses[i].ToGodot();

            content.Aabb = meshUploadData.bounds.ToGodot();
            RenderingServer.MeshSetCustomAabb(content.Mesh, content.Aabb);

            if (_layerVariant >= 0 && content.Surfaces is not null)
                for (var i = 0; i < content.Surfaces.Length; i++) GetLayerMesh(content, (MeshVariant)_layerVariant, i);

            content.Blendshapes?.Prepare(content, ((MeshVariant)_deformedVariant, _deformedSplit));

            //replaces an earlier upload that wasn't shown yet
            Interlocked.Exchange(ref _uploaded, content)?.Free();
            Changed.Enqueue(this);
        }
        catch (Exception e)
        {
            GD.Print($"Mesh upload error: {e}");
            content.Free();
        }
    }
}