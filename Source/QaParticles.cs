using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using Renderite.Godot.Source.SharedMemory;
using Renderite.Shared;
using Renderite.Godot.Source.Helpers;
using Environment = Godot.Environment;
using File = System.IO.File;
using Path = System.IO.Path;

namespace Renderite.Godot.Source;

/// <summary>
/// The renderer's side of tools/particles.py, in a scene of its own without the game. Sends the test data the same way as the host does, through shared memory
/// </summary>
public partial class QaParticles : Node
{
    public class NodeData { public float[] position { get; set; } public float[] rotation { get; set; } public float[] scale { get; set; } }
    public class ViewData { public float[] position { get; set; } public float[] target { get; set; } public float roll { get; set; } public float fov { get; set; } public float size { get; set; } public bool orthographic { get; set; } }
    public class MeshInfo { public string name { get; set; } public float[] positions { get; set; } public float[] normals { get; set; } public float[] tangents { get; set; } public float[] uv { get; set; } public int[] colors { get; set; } public int[] indices { get; set; } public int[] submeshes { get; set; } }
    public class MaterialInfo { public string shader { get; set; } public string[] keywords { get; set; } public string texture { get; set; } public string normalMap { get; set; } public float[] color { get; set; } public float srcBlend { get; set; } public float dstBlend { get; set; } public float zWrite { get; set; } public float cull { get; set; } public int queue { get; set; } }
    public class RendererInfo
    {
        public string kind { get; set; }
        public int alignment { get; set; }
        public int textureMode { get; set; }
        public int lightType { get; set; }
        public int shadow { get; set; }
        public float minSize { get; set; }
        public float maxSize { get; set; }
        public bool lighting { get; set; }
        public int[] grid { get; set; }
        public int[] frames { get; set; }
        public int[] trails { get; set; }
        public float[] positions { get; set; }
        public float[] rotations { get; set; }
        public float[] sizes { get; set; }
        public float[] colors { get; set; }
        public float[] lights { get; set; }
        public string mesh { get; set; }
        public MaterialInfo material { get; set; }
        public MaterialInfo[] materials { get; set; }
        public int sortingOrder { get; set; }
        public NodeData node { get; set; }
    }
    public class CaseInfo { public string name { get; set; } public int width { get; set; } public int height { get; set; } public ViewData camera { get; set; } public RendererInfo[] renderers { get; set; } }
    public class CasesInfo { public MeshInfo[] meshes { get; set; } public CaseInfo[] cases { get; set; } }

    private CasesInfo _cases;
    private string _folder;
    private SubViewport _viewport;
    private Camera3D _camera;
    private int _nextId = 1;
    private readonly List<int> _views = [];

    private static AssetManager Assets => RendererManager.Instance.AssetManager;

    public override void _Ready() => _ = Run();

    private async Task Run()
    {
        try
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); //until Main is ready
            var arguments = OS.GetCmdlineUserArgs();
            _folder = arguments[0];
            //only for its asset manager. it's not in the tree, so it doesn't start the game
            RendererManager.Instance = new RendererManager();
            _ = new SharedMemoryAccessor($"qa{System.Environment.ProcessId}");
            _cases = JsonSerializer.Deserialize<CasesInfo>(File.ReadAllText(Path.Combine(_folder, "cases.json")));
            _viewport = new SubViewport { Msaa3D = Viewport.Msaa.Msaa4X, RenderTargetUpdateMode = SubViewport.UpdateMode.Always, World3D = Main.Instance.GetWorld3D() };
            AddChild(_viewport);
            _camera = new Camera3D
            {
                Near = 0.05f, Far = 100,
                Environment = new Environment
                {
                    BackgroundMode = Environment.BGMode.Color, BackgroundColor = new Color(0.25f, 0.25f, 0.3f),
                    AmbientLightSource = Environment.AmbientSource.Disabled, ReflectedLightSource = Environment.ReflectionSource.Disabled,
                    TonemapMode = Environment.ToneMapper.Linear,
                },
            };
            _viewport.AddChild(_camera);
            GlobalLighting.Apply(new RenderSH2(), Vector3.Zero);
            if (arguments.Length > 1 && arguments[1] == "benchmark") await Benchmark();
            else foreach (var info in _cases.cases) await Render(info);
        }
        catch (Exception e)
        {
            GD.PrintErr(e);
        }
        GetTree().Quit();
    }

    private async Task Render(CaseInfo info)
    {
        var space = CreateSpace(info);
        await Frames(6);
        _viewport.GetTexture().GetImage().SavePng(Path.Combine(_folder, "godot", info.name + ".png"));
        space.Cleanup();
        space.Free();
        await Frames(1);
    }
    private async Task Frames(int count)
    {
        for (var i = 0; i < count; i++) await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
    }

    private RenderSpace CreateSpace(CaseInfo info)
    {
        _viewport.Size = new Vector2I(info.width, info.height);
        var view = info.camera;
        _camera.Projection = view.orthographic ? Camera3D.ProjectionType.Orthogonal : Camera3D.ProjectionType.Perspective;
        if (view.orthographic) _camera.Size = view.size * 2;
        else _camera.Fov = view.fov;
        _camera.LookAtFromPosition(Position(view.position), Position(view.target));
        _camera.RotateObjectLocal(Vector3.Back, Mathf.DegToRad(view.roll));

        var space = new RenderSpace();
        Main.Instance.AddChild(space);
        var renderers = info.renderers;
        var update = new RenderSpaceUpdate
        {
            isActive = true,
            transformsUpdate = new TransformsUpdate
            {
                targetTransformCount = renderers.Length,
                poseUpdates = Share(renderers.Select((r, i) => new TransformPoseUpdate
                {
                    transformId = i,
                    pose = new RenderTransform { position = Render3(r.node.position), rotation = Render4(r.node.rotation), scale = Render3(r.node.scale) },
                }).ToArray()),
            },
            billboardBuffersUpdate = new BillboardRenderBufferUpdate(),
            meshRenderBuffersUpdate = new MeshRenderBufferUpdate(),
            trailRenderersUpdate = new TrailsRendererUpdate(),
            lightsBufferRenderersUpdate = new LightsBufferRendererUpdate(),
            meshRenderersUpdate = new MeshRenderablesUpdate(),
        };
        int[] Nodes(string kind) => Enumerable.Range(0, renderers.Length).Where(i => renderers[i].kind == kind).ToArray();
        var ids = renderers.Select(_ => _nextId++).ToArray();
        _benchmarkIds = ids;
        var materials = renderers.Select(r => r.kind is "lights" or "stack" ? -1 : CreateMaterial(r.material)).ToArray();

        var nodes = Nodes("billboard");
        update.billboardBuffersUpdate.additions = Share(nodes);
        update.billboardBuffersUpdate.states = Share(nodes.Select((n, i) => new BillboardRenderBufferState
        {
            renderableIndex = i, pointRenderBufferAssetId = ids[n], materialAssetId = materials[n], alignment = (BillboardAlignment)renderers[n].alignment,
            minBillboardScreenSize = renderers[n].minSize, maxBillboardScreenSize = renderers[n].maxSize,
        }).ToArray());
        nodes = Nodes("mesh");
        update.meshRenderBuffersUpdate.additions = Share(nodes);
        update.meshRenderBuffersUpdate.states = Share(nodes.Select((n, i) => new MeshRenderBufferState
        {
            renderableIndex = i, pointRenderBufferAssetId = ids[n], materialAssetId = materials[n], alignment = (MeshAlignment)renderers[n].alignment, meshAssetId = GetMesh(renderers[n].mesh),
        }).ToArray());
        nodes = Nodes("trail");
        update.trailRenderersUpdate.additions = Share(nodes);
        update.trailRenderersUpdate.states = Share(nodes.Select((n, i) => new TrailsRendererState
        {
            renderableIndex = i, trailsRenderBufferAssetId = ids[n], materialAssetId = materials[n], textureMode = (TrailTextureMode)renderers[n].textureMode, generateLightingData = renderers[n].lighting,
        }).ToArray());
        nodes = Nodes("lights");
        update.lightsBufferRenderersUpdate.additions = Share(nodes);
        update.lightsBufferRenderersUpdate.states = Share(nodes.Select((n, i) => new LightsBufferRendererState
        {
            renderableIndex = i, globalUniqueId = ids[n], lightType = (Renderite.Shared.LightType)renderers[n].lightType, shadowType = (ShadowType)renderers[n].shadow, shadowBias = 0.05f, shadowNormalBias = 0.4f,
        }).ToArray());

        nodes = Nodes("stack");
        update.meshRenderersUpdate.additions = Share(nodes);
        update.meshRenderersUpdate.meshStates = Share(nodes.Select((n, i) => new MeshRendererState
        {
            renderableIndex = i, meshAssetId = GetMesh(renderers[n].mesh), materialCount = renderers[n].materials.Length, sortingOrder = renderers[n].sortingOrder,
        }).ToArray());
        update.meshRenderersUpdate.meshMaterialsAndPropertyBlocks = Share(nodes.SelectMany(n => renderers[n].materials.Select(GetSharedMaterial)).ToArray());

        for (var i = 0; i < renderers.Length; i++) UploadData(renderers[i], ids[i]);
        space.HandleUpdate(update);
        for (var i = 0; i < renderers.Length; i++)
            if (renderers[i].kind == "lights") SubmitLights(renderers[i], ids[i]);
        MeshAsset.ApplyUploads();
        Assets.RenderBuffers.ApplyUploads();
        FreeShared();
        return space;
    }

    //without the answers to the host
    private void UploadData(RendererInfo r, int id)
    {
        if (r.kind is "lights" or "stack") return;
        var bytes = new List<byte>();
        int Add<T>(T[] values) where T : unmanaged
        {
            var offset = bytes.Count;
            bytes.AddRange(MemoryMarshal.AsBytes(values.AsSpan()));
            return offset;
        }
        if (r.kind == "trail")
        {
            var upload = new TrailRenderBufferUpload
            {
                assetId = id, trailsCount = r.trails.Length / 4, trailPointCount = r.sizes.Length,
                trailsOffset = Add(r.trails), positionsOffset = Add(r.positions), colorsOffset = Add(r.colors), sizesOffset = Add(r.sizes),
            };
            upload.buffer = Share(bytes.ToArray());
            Assets.RenderBuffers.GetTrails(id).Upload(data => data.Convert(upload));
        }
        else
        {
            var upload = new PointRenderBufferUpload
            {
                assetId = id, count = r.positions.Length / 3, frameGridSize = new RenderVector2i(r.grid[0], r.grid[1]),
                positionsOffset = Add(r.positions), rotationsOffset = Add(r.rotations), sizesOffset = Add(r.sizes), colorsOffset = Add(r.colors),
                frameIndexesOffset = r.frames.Length > 0 ? Add(r.frames.Select(i => (ushort)i).ToArray()) : -1,
            };
            upload.buffer = Share(bytes.ToArray());
            Assets.RenderBuffers.GetPoints(id).Upload(data => data.Convert(upload));
        }
    }
    private void SubmitLights(RendererInfo r, int id)
    {
        var lights = r.lights.Chunk(13).Select(l => new LightData
        {
            point = Render3(l), orientation = new RenderQuaternion(l[3], l[4], l[5], l[6]), color = new RenderVector3(l[7], l[8], l[9]), intensity = l[10], range = l[11], angle = l[12],
        }).ToArray();
        Assets.RenderBuffers.Lights[id].Submit(new LightsBufferRendererSubmission { lightsBufferUniqueId = id, lightsCount = lights.Length, lights = Share(lights) });
    }

    private readonly Dictionary<string, int> _meshes = new();
    private int GetMesh(string name)
    {
        if (_meshes.TryGetValue(name, out var id)) return id;
        var info = _cases.meshes.First(i => i.name == name);
        var upload = new MeshUploadData
        {
            assetId = _meshes[name] = id = _nextId++,
            vertexCount = info.positions.Length / 3,
            indexBufferFormat = IndexBufferFormat.UInt32,
            vertexAttributes =
            [
                new(VertexAttributeType.Position, VertexAttributeFormat.Float32, 3), new(VertexAttributeType.Normal, VertexAttributeFormat.Float32, 3),
                new(VertexAttributeType.Tangent, VertexAttributeFormat.Float32, 4), new(VertexAttributeType.Color, VertexAttributeFormat.UNorm8, 4), new(VertexAttributeType.UV0, VertexAttributeFormat.Float32, 2),
            ],
            submeshes = [],
            bounds = new RenderBoundingBox { extents = Render3([3, 3, 3]) },
            blendshapeBuffers = [],
        };
        var start = 0;
        foreach (var count in info.submeshes)
        {
            upload.submeshes.Add(new SubmeshBufferDescriptor(SubmeshTopology.Triangles, start, count, default));
            start += count;
        }
        var bytes = new List<byte>();
        for (var i = 0; i < upload.vertexCount; i++)
        {
            bytes.AddRange(MemoryMarshal.AsBytes(info.positions.AsSpan(i * 3, 3)));
            bytes.AddRange(MemoryMarshal.AsBytes(info.normals.AsSpan(i * 3, 3)));
            bytes.AddRange(MemoryMarshal.AsBytes(info.tangents.AsSpan(i * 4, 4)));
            bytes.AddRange(info.colors.AsSpan(i * 4, 4).ToArray().Select(c => (byte)c));
            bytes.AddRange(MemoryMarshal.AsBytes(info.uv.AsSpan(i * 2, 2)));
        }
        bytes.AddRange(MemoryMarshal.AsBytes(info.indices.AsSpan()));
        bytes.AddRange(new byte[upload.vertexCount]); //bone counts
        upload.buffer = Share(bytes.ToArray());
        Assets.GetMesh(id).Upload(upload);
        return id;
    }

    private readonly Dictionary<string, int> _sharedMaterials = new();
    private int GetSharedMaterial(MaterialInfo info)
    {
        if (info.shader == "") return -1;
        var key = JsonSerializer.Serialize(info);
        return _sharedMaterials.TryGetValue(key, out var id) ? id : _sharedMaterials[key] = CreateMaterial(info);
    }
    private int CreateMaterial(MaterialInfo info)
    {
        var manager = Assets.MaterialManager;
        var name = string.Join(' ', info.keywords.Prepend(info.shader));
        if (!manager.Shaders.TryGetValue(name, out var shader))
            manager.Shaders[name] = shader = new ShaderInstance
            {
                Name = name,
                BaseShader = string.Concat(info.keywords.Select(k => $"#define {k}\n")) + ResourceLoader.Load<Shader>($"res://Resources/Shaders/{info.shader}.gdshader").Code,
            };
        var material = new MaterialInstance { Shader = shader, UseBlendMode = true };
        MaterialManager.ApplyRenderQueue(material, info.queue);
        void Set(string property, float value) => MaterialManager.ApplyFloat(material, PropertyId(property), value);
        material.Type = info.keywords.Contains("_ALPHATEST") ? MaterialRenderType.TransparentCutout : info.dstBlend != 0 ? MaterialRenderType.Transparent : MaterialRenderType.Opaque;
        Set("_SrcBlend", info.srcBlend);
        Set("_DstBlend", info.dstBlend);
        Set("_ZWrite", info.zWrite);
        Set("_Cull", info.cull);
        material.SetValue("_Color", new Vector4(info.color[0], info.color[1], info.color[2], info.color[3]));
        if (info.texture != "") material.SetTexture(PropertyId(info.shader == "Unlit" ? "_Tex" : "_MainTex"), LoadTexture(info.texture, true));
        if (info.normalMap != "") material.SetTexture(PropertyId("_NormalMap"), LoadTexture(info.normalMap, false));
        var id = _nextId++;
        manager.Materials[id] = material;
        return id;
    }
    private static int PropertyId(string name)
    {
        if (!MaterialManager.PropertyIdMap.Contains(name)) MaterialManager.PropertyIdMap.Add(name);
        return MaterialManager.PropertyIdMap.IndexOf(name);
    }
    private readonly Dictionary<string, TextureEntry> _textures = new();
    private TextureEntry LoadTexture(string path, bool srgb)
    {
        if (_textures.TryGetValue(path, out var entry)) return entry;
        var image = Image.LoadFromFile(path);
        image.FlipY(); //the engine sends the bottom row first
        return _textures[path] = new TextureEntry { Rid = SafeCalls.CreateTexture(image), Flags = TextureFlags.FilterLinear | (srgb ? TextureFlags.ProfileSRGB : TextureFlags.ProfileLinear) };
    }

    private SharedMemoryBufferDescriptor<T> Share<T>(T[] values) where T : unmanaged
    {
        if (values.Length == 0) return default;
        var bytes = MemoryMarshal.AsBytes(values.AsSpan());
        var id = _nextId++;
        _views.Add(id);
        var descriptor = new SharedMemoryBufferDescriptor<T>(id, bytes.Length / 8 * 8 + 32, 0, bytes.Length);
        bytes.CopyTo(MemoryMarshal.AsBytes(SharedMemoryAccessor.Instance.AccessData(descriptor)));
        return descriptor;
    }
    private void FreeShared()
    {
        foreach (var view in _views) SharedMemoryAccessor.Instance.ReleaseView(view);
        _views.Clear();
    }

    private static Vector3 Position(float[] v) => new(-v[0], v[1], v[2]);
    private static RenderVector3 Render3(float[] v) => new(v[0], v[1], v[2]);
    private static RenderQuaternion Render4(float[] v) => new(v[0], v[1], v[2], v[3]);

    /// <summary>
    /// Sends every case's data again each frame, like the host, and measures how long it takes
    /// </summary>
    private async Task Benchmark()
    {
        GetWindow().Size = new Vector2I(64, 64);
        RenderingServer.ViewportSetMeasureRenderTime(_viewport.GetViewportRid(), true);
        foreach (var info in _cases.cases)
        {
            var space = CreateSpace(info);
            await Frames(30);
            double convert = 0, apply = 0, cpu = 0, gpu = 0, frame = 0;
            const int count = 200;
            var ids = Assets.RenderBuffers;
            var watch = new Stopwatch();
            var last = Time.GetTicksUsec();
            var memory = OS.GetStaticMemoryUsage();
            for (var i = 0; i < count; i++)
            {
                watch.Restart();
                foreach (var (r, id) in info.renderers.Zip(_benchmarkIds)) UploadData(r, id);
                convert += watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                ids.ApplyUploads();
                apply += watch.Elapsed.TotalMilliseconds;
                await Frames(1);
                FreeShared();
                cpu += RenderingServer.ViewportGetMeasuredRenderTimeCpu(_viewport.GetViewportRid());
                gpu += RenderingServer.ViewportGetMeasuredRenderTimeGpu(_viewport.GetViewportRid());
                frame += (Time.GetTicksUsec() - last) / 1000.0;
                last = Time.GetTicksUsec();
            }
            GD.Print($"{info.name}: convert {convert / count:0.000} apply {apply / count:0.000} render cpu {cpu / count:0.000} gpu {gpu / count:0.000} frame {frame / count:0.000} ms, memory {(long)(OS.GetStaticMemoryUsage() - memory) / 1024} KB, video {Performance.GetMonitor(Performance.Monitor.RenderVideoMemUsed) / 1048576:0} MB");
            space.Cleanup();
            space.Free();
            await Frames(2);
        }
    }
    private int[] _benchmarkIds = [];
}
