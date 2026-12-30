using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Renderite.Godot.Source.Helpers;
using Renderite.Godot.Source.Scene;
using Renderite.Godot.Source.SharedMemory;
using Renderite.Shared;
using Environment = Godot.Environment;

namespace Renderite.Godot.Source.Cameras;

/// <summary>
/// Pictures the host asks for: photos, and thumbnails of worlds and items. The host reads the shared memory as soon as the next frame
/// starts, there's no message for a finished or failed picture. So these draw with the current frame, and the next one only
/// starts when the pixels are there, like in unity
/// </summary>
public static class CameraTasks
{
    private sealed class Job
    {
        public SharedMemoryBufferDescriptor<byte> Target;
        public TextureFormat Format;
        public TaskPicture Picture;
        public uint Mask;
        public uint Exclusion;
        public TransformNode[] Nodes;
    }
    private static readonly List<Job> Jobs = [];
    private static readonly List<TaskPicture> Unused = [];
    private static int _framesDrawn;
    public static IEnumerable<ILodCamera> LodCameras => Jobs.Select(i => i.Picture);

    /// <summary>
    /// Call this after everything else has been updated, but before ViewOverrides
    /// </summary>
    public static void Start(List<CameraRenderTask> tasks, IReadOnlyDictionary<int, RenderSpace> spaces)
    {
        foreach (var picture in Unused.Where(i => i.UnusedFrames++ > 600).ToArray())
        {
            Unused.Remove(picture);
            picture.Free();
        }
        if (tasks is null) return;
        _framesDrawn = Engine.GetFramesDrawn();
        foreach (var task in tasks)
        {
            try
            {
                if (spaces.TryGetValue(task.renderSpaceId, out var space) && space.IsActive && RenderingServer.GetRenderingDevice() is not null) Start(task, space);
                else SharedMemoryAccessor.Instance.AccessData(task.resultData).Clear();
            }
            catch (Exception ex)
            {
                GD.PushError($"A picture for the host failed: {ex}");
                SharedMemoryAccessor.Instance.AccessData(task.resultData).Clear();
            }
        }
    }

    private static void Start(CameraRenderTask task, RenderSpace space)
    {
        var parameters = task.parameters;
        var job = new Job { Target = task.resultData, Format = parameters.textureFormat };
        TransformNode[] GetNodes(List<int> ids) => (ids ?? []).Select(i => space.Nodes.ElementAtOrDefault(i)).OfType<TransformNode>().ToArray();
        TransformNode[] only = GetNodes(task.onlyRenderList), excluded = GetNodes(task.excludeRenderList);
        job.Nodes = [..only, ..excluded];

        var mask = TransformNode.DefaultMask | (parameters.renderPrivateUI ? TransformNode.PrivateMask : 0);
        if (only.Length > 0)
        {
            job.Mask = CameraInstance.TakeMask();
            if (job.Mask != 0) mask = job.Mask; //otherwise all are used, and it has to show everything
            foreach (var node in only) node.SetCameraMask(job.Mask, true);
            foreach (var node in excluded) node.SetCameraMask(job.Mask, false);
        }
        else if (excluded.Length > 0)
        {
            job.Exclusion = CameraInstance.TakeMask();
            foreach (var node in excluded) node.ExcludeFrom(job.Exclusion, true);
        }

        var size = parameters.resolution.ToGodot();
        var isPanorama = parameters.fov >= 180f;
        job.Picture = Unused.FirstOrDefault(i => i.Size == size && i.IsPanorama == isPanorama) ?? new TaskPicture(size, isPanorama);
        Unused.Remove(job.Picture);
        Jobs.Add(job);
        job.Picture.Draw(task, mask, job.Exclusion);
    }

    /// <summary>
    /// Only for closing
    /// </summary>
    public static void Free()
    {
        foreach (var picture in Jobs.Select(i => i.Picture).Concat(Unused))
        {
            picture.Stop();
            picture.Free();
        }
        Jobs.Clear();
        Unused.Clear();
    }

    /// <summary>
    /// Writes the pictures of the last frame. Has to be called before the host is told that the next frame starts
    /// </summary>
    public static void Finish()
    {
        if (Jobs.Count == 0) return;
        //godot draws nothing while the window is minimized
        if (Engine.GetFramesDrawn() == _framesDrawn) RenderingServer.ForceDraw(false);
        foreach (var job in Jobs)
        {
            var target = SharedMemoryAccessor.Instance.AccessData(job.Target);
            try
            {
                PixelFormats.Write(job.Picture.Read(), job.Picture.Size, job.Format, target);
            }
            catch (Exception ex)
            {
                GD.PushError($"A picture for the host failed: {ex}");
                target.Clear();
            }
            foreach (var node in job.Nodes)
            {
                if (!GodotObject.IsInstanceValid(node)) continue;
                if (job.Mask != 0) node.SetCameraMask(job.Mask, null);
                if (job.Exclusion != 0) node.ExcludeFrom(job.Exclusion, false);
            }
            job.Picture.Stop();
            CameraInstance.ReturnMask(job.Mask | job.Exclusion);
            job.Picture.UnusedFrames = 0;
            Unused.Add(job.Picture);
        }
        Jobs.Clear();
    }
}

/// <summary>
/// The viewports for a picture. The camera, or the six cameras of a panorama, draw linear colors, and a canvas in another viewport turns
/// them into the 8 bit sRGB picture unity makes
/// </summary>
public sealed class TaskPicture : ILodCamera
{
    private static readonly StringName HasBackgroundName = "has_background";
    private static readonly StringName BackgroundName = "background";
    private static readonly StringName RotationName = "rotation";

    private const string FlatShader = """
        shader_type canvas_item;
        render_mode unshaded, blend_disabled;
        uniform sampler2D face0 : filter_nearest;
        uniform vec4 background;
        uniform bool has_background;
        vec3 to_srgb(vec3 c) {
            c = clamp(c, vec3(0.0), vec3(1.0));
            return mix(c * 12.92, 1.055 * pow(c, vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c));
        }
        vec4 get(vec2 uv);
        void fragment() {
            vec4 color = get(UV);
            if (has_background) color = vec4(color.rgb + background.rgb * (1.0 - color.a), max(color.a, background.a));
            COLOR = vec4(to_srgb(color.rgb), color.a);
        }
        """;
    private const string FlatSample = "vec4 get(vec2 uv) { return textureLod(face0, uv, 0.0); }";
    //x is to the right, y up and z to the front
    private const string PanoramaSample = """
        uniform sampler2D face1 : filter_linear;
        uniform sampler2D face2 : filter_linear;
        uniform sampler2D face3 : filter_linear;
        uniform sampler2D face4 : filter_linear;
        uniform sampler2D face5 : filter_linear;
        uniform mat3 rotation;
        vec4 get(vec2 uv) {
            float x = uv.x * TAU; //unity has the front at the edges
            float y = (0.5 - uv.y) * PI;
            vec3 d = rotation * vec3(sin(x) * cos(y), sin(y), -cos(x) * cos(y));
            vec3 a = abs(d);
            if (a.z >= a.x && a.z >= a.y) {
                if (d.z < 0.0) return textureLod(face0, vec2(d.x, -d.y) / a.z * 0.5 + 0.5, 0.0);
                return textureLod(face1, vec2(-d.x, -d.y) / a.z * 0.5 + 0.5, 0.0);
            }
            if (a.x >= a.y) {
                if (d.x < 0.0) return textureLod(face2, vec2(-d.z, -d.y) / a.x * 0.5 + 0.5, 0.0);
                return textureLod(face3, vec2(d.z, -d.y) / a.x * 0.5 + 0.5, 0.0);
            }
            if (d.y > 0.0) return textureLod(face4, vec2(d.x, -d.z) / a.y * 0.5 + 0.5, 0.0);
            return textureLod(face5, vec2(d.x, d.z) / a.y * 0.5 + 0.5, 0.0);
        }
        """;
    //front, back, left, right, up, down, for a camera that looks along -Z
    private static readonly Basis[] Faces = new (Vector3 forward, Vector3 up)[]
    {
        (Vector3.Forward, Vector3.Up), (Vector3.Back, Vector3.Up), (Vector3.Left, Vector3.Up), (Vector3.Right, Vector3.Up), (Vector3.Up, Vector3.Back), (Vector3.Down, Vector3.Forward),
    }.Select(i => Basis.LookingAt(i.forward, i.up)).ToArray();
    private static readonly StringName[] FaceNames = Enumerable.Range(0, 6).Select(i => new StringName($"face{i}")).ToArray();
    private static readonly Rid[] Shaders = new Rid[2];

    public readonly Vector2I Size;
    public readonly bool IsPanorama;
    public int UnusedFrames;

    private readonly Rid _output = RenderingServer.ViewportCreate();
    private readonly Rid _canvas = RenderingServer.CanvasCreate();
    private readonly Rid _item = RenderingServer.CanvasItemCreate();
    private readonly Rid _material = RenderingServer.MaterialCreate();
    private readonly Rid[] _viewports;
    private readonly Rid[] _cameras;
    private readonly Environment _environment = CameraInstance.CreateEnvironment();
    private readonly Vector2I _viewSize;

    public TaskPicture(Vector2I size, bool isPanorama)
    {
        Size = size;
        IsPanorama = isPanorama;
        ref var shader = ref Shaders[isPanorama ? 1 : 0];
        if (!shader.IsValid)
        {
            shader = RenderingServer.ShaderCreate();
            var code = FlatShader.Replace("vec4 get(vec2 uv);", isPanorama ? PanoramaSample : FlatSample);
            RenderingServer.ShaderSetCode(shader, isPanorama ? code.Replace("filter_nearest", "filter_linear") : code);
        }
        RenderingServer.MaterialSetShader(_material, shader);
        RenderingServer.CanvasItemSetParent(_item, _canvas);
        RenderingServer.CanvasItemSetMaterial(_item, _material);
        RenderingServer.CanvasItemAddRect(_item, new Rect2(Vector2.Zero, size), Colors.White);

        SetUpViewport(_output, size, Main.Instance.GetViewport().GetViewportRid());
        RenderingServer.ViewportSetDisable3D(_output, true);
        RenderingServer.ViewportSetTransparentBackground(_output, true);
        RenderingServer.ViewportAttachCanvas(_output, _canvas);

        //the size unity uses for the sides of the cube
        var side = isPanorama ? Mathf.NearestPo2((int)Mathf.Sqrt(size.X * size.Y / 6f)) : 0;
        _cameras = Enumerable.Range(0, isPanorama ? 6 : 1).Select(_ => RenderingServer.CameraCreate()).ToArray();
        _viewSize = isPanorama ? new Vector2I(side, side) : size;
        _viewports = _cameras.Select((camera, i) =>
        {
            var viewport = RenderingServer.ViewportCreate();
            SetUpViewport(viewport, _viewSize, _output);
            RenderingServer.ViewportSetUseHdr2D(viewport, true); //linear
            RenderingServer.ViewportSetScenario(viewport, Main.Scenario);
            RenderingServer.ViewportAttachCamera(viewport, camera);
            RenderTextureEntry.SetShadows(viewport, true);
            RenderingServer.MaterialSetParam(_material, FaceNames[i], RenderingServer.ViewportGetTexture(viewport));
            return viewport;
        }).ToArray();
    }
    /// <param name="parent">The viewport to draw this before</param>
    private static void SetUpViewport(Rid viewport, Vector2I size, Rid parent)
    {
        RenderingServer.ViewportSetUpdateMode(viewport, RenderingServer.ViewportUpdateMode.Disabled);
        RenderingServer.ViewportSetSize(viewport, size.X, size.Y);
        RenderingServer.ViewportSetParentViewport(viewport, parent);
        RenderingServer.ViewportSetActive(viewport, true);
    }

    //all sides of a panorama see the same LOD levels
    private LodView? _lodView;
    LodView? ILodCamera.LodView => _lodView is { } view ? view with { CullMask = ViewContexts.GetCullMask(_cameras[0]) } : null;
    uint ILodCamera.LodMask
    {
        get;
        set
        {
            field = value;
            foreach (var camera in _cameras) ViewContexts.SetLodMask(camera, value);
        }
    }

    /// <param name="mask">The layers it draws</param>
    /// <param name="exclusion">See ViewContexts.Set</param>
    public void Draw(CameraRenderTask task, uint mask, uint exclusion)
    {
        var parameters = task.parameters;
        var near = Mathf.Max(parameters.nearClip, 1e-4f);
        var far = Mathf.Max(parameters.farClip, near + 1e-4f);
        //unity's cameras look along +Z
        var transform = new Transform3D(new Basis(task.rotation.ToGodot().Normalized()) * new Basis(Vector3.Up, Mathf.Pi), task.position.ToGodot());
        var isSky = parameters.clearMode is CameraClearMode.Skybox;
        var orthographic = !IsPanorama && parameters.projection is CameraProjection.Orthographic;
        var halfHeight = IsPanorama ? 1f : orthographic ? Mathf.Max(parameters.orthographicSize, 1e-6f) : Mathf.Tan(Mathf.DegToRad(Mathf.Clamp(parameters.fov, 1f, 179f)) * 0.5f);
        _lodView = new LodView(transform.Origin, halfHeight, orthographic, 0);
        _environment.GlowEnabled = false;
        if (parameters.postProcessing) PostProcessing.SetBloom(_environment, _viewSize);
        for (var i = 0; i < _cameras.Length; i++)
        {
            var camera = _cameras[i];
            if (IsPanorama) RenderingServer.CameraSetPerspective(camera, 90f, near, far);
            else if (parameters.projection is CameraProjection.Orthographic) RenderingServer.CameraSetOrthogonal(camera, Mathf.Max(parameters.orthographicSize, 1e-6f) * 2f, near, far);
            else RenderingServer.CameraSetPerspective(camera, Mathf.Clamp(parameters.fov, 1f, 179f), near, far);
            RenderingServer.CameraSetTransform(camera, IsPanorama ? new Transform3D(Faces[i], transform.Origin) : transform);
            RenderingServer.CameraSetEnvironment(camera, !isSky ? _environment.GetRid() : parameters.postProcessing ? PostProcessing.GetSky(_viewSize) : new Rid());
            ViewContexts.Set(camera, RenderingContext.RenderToAsset, mask, true, exclusion);
            AmbientOcclusion.Set(camera, parameters.postProcessing ? AmbientOcclusion.CameraIntensity : 0f, isPicture: true);
            ScreenReflections.Set(camera, parameters.postProcessing && parameters.screenSpaceReflections && !orthographic, true);
            RenderingServer.ViewportSetTransparentBackground(_viewports[i], !isSky);
            RenderingServer.ViewportSetScreenSpaceAA(_viewports[i], parameters.postProcessing ? RenderingServer.ViewportScreenSpaceAA.Smaa : RenderingServer.ViewportScreenSpaceAA.Disabled);
            RenderingServer.ViewportSetUpdateMode(_viewports[i], RenderingServer.ViewportUpdateMode.Once);
        }
        RenderingServer.MaterialSetParam(_material, HasBackgroundName, !isSky);
        var color = parameters.clearMode is CameraClearMode.Color ? parameters.clearColor : default;
        RenderingServer.MaterialSetParam(_material, BackgroundName, color.ToLinearBackground());
        RenderingServer.MaterialSetParam(_material, RotationName, transform.Basis);
        RenderingServer.ViewportSetUpdateMode(_output, RenderingServer.ViewportUpdateMode.Once);
    }

    /// <summary>
    /// RGBA pixels from top to bottom. Waits for the graphics card
    /// </summary>
    public byte[] Read() => RenderingServer.GetRenderingDevice().TextureGetData(RenderingServer.TextureGetRdTexture(RenderingServer.ViewportGetTexture(_output)), 0);

    public void Stop()
    {
        _lodView = null;
        Scene.LodCameras.Release(this);
        foreach (var camera in _cameras)
        {
            ScreenReflections.Set(camera, false);
            ViewContexts.Remove(camera);
        }
    }

    public void Free()
    {
        foreach (var viewport in _viewports) RenderingServer.FreeRid(viewport);
        foreach (var camera in _cameras) RenderingServer.FreeRid(camera);
        RenderingServer.FreeRid(_output);
        RenderingServer.FreeRid(_item);
        RenderingServer.FreeRid(_canvas);
        RenderingServer.FreeRid(_material);
    }
}
