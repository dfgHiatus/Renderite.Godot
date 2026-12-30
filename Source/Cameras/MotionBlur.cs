using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Godot;
using Renderite.Godot.Source.Helpers;
using Renderite.Godot.Source.Splats;
using Device = Godot.RenderingDevice;

namespace Renderite.Godot.Source.Cameras;

/// <summary>
/// Unity's motion blur. Godot has none, so it's a compositor effect after the transparent objects and before bloom, like in unity. Cameras
/// without it have no effect, so it costs nothing then
/// </summary>
public static class MotionBlur
{
    /// <summary>
    /// How long the shutter is open, in frames. That's 180 degrees, unity's renderer uses it for all cameras but the user's own view
    /// </summary>
    private const float DefaultShutter = 0.5f;

    /// <summary>
    /// Whether things that move by themselves are blurred too, or only by the camera's movement
    /// </summary>
    public static bool HasObjects = false;

    private static readonly Dictionary<Rid, MotionBlurEffect> Effects = new();
    private static readonly Lazy<Task> Loading = new(() => Task.Run(MotionBlurDrawing.LoadShaders));

    /// <summary>
    /// For the user's own view, every frame. Photos and VR never have it in unity
    /// </summary>
    /// <param name="intensity">From the settings, 1 is a shutter that's open for the whole frame</param>
    /// <param name="space">Another one means that everything changed, then there's nothing to blur</param>
    public static void SetMain(Camera3D camera, float intensity, int space) =>
        Set(camera.GetCameraRid(), intensity, camera.GlobalBasis.Scale.X, space);

    /// <summary>
    /// For cameras in worlds
    /// </summary>
    public static void Set(Rid camera, bool enabled, float scale) => Set(camera, enabled ? DefaultShutter : 0f, scale, 0);

    private static void Set(Rid camera, float shutter, float scale, int space)
    {
        //like unity's Approximately
        if (shutter < 1e-5f)
        {
            Remove(camera);
            return;
        }
        if (RenderingServer.GetRenderingDevice() is null) return;
        if (!Effects.TryGetValue(camera, out var effect))
        {
            _ = Loading.Value;
            Effects[camera] = effect = new MotionBlurEffect();
            CameraEffects.Set(camera, CameraEffect.MotionBlur, effect);
        }
        effect.Shutter = shutter;
        if (effect.NeedsMotionVectors != HasObjects) effect.NeedsMotionVectors = HasObjects;
        effect.Scale = scale > 0f && float.IsFinite(scale) ? scale : 1f;
        effect.Space = space;
    }
    /// <summary>
    /// The shaders are compiled in the background the first time, the picture just isn't blurred until then
    /// </summary>
    public static bool IsLoaded => Loading.IsValueCreated && Loading.Value.IsCompletedSuccessfully;

    public static void Remove(Rid camera)
    {
        if (!Effects.Remove(camera, out var effect)) return;
        CameraEffects.Set(camera, CameraEffect.MotionBlur, null);
        effect.Dispose();
    }

    /// <summary>
    /// Only for closing
    /// </summary>
    public static void Free()
    {
        foreach (var camera in Effects.Keys.ToArray()) Remove(camera);
        if (Loading.IsValueCreated) MotionBlurDrawing.Free(Loading.Value);
    }
}

/// <summary>
/// The motion blur of one camera
/// </summary>
public partial class MotionBlurEffect : CompositorEffect
{
    /// <summary>
    /// In frames
    /// </summary>
    public float Shutter;
    /// <summary>
    /// The size of the user
    /// </summary>
    public float Scale = 1f;
    public int Space;

    private readonly record struct View(Transform3D Transform, Projection Projection, Vector2I Size, int Space, int Frame);
    private View? _last;
    private float _lastDistance, _lastAngle;

    public MotionBlurEffect()
    {
        EffectCallbackType = EffectCallbackTypeEnum.PostTransparent;
        AccessResolvedDepth = true;
    }

    public override void _RenderCallback(int effectCallbackType, RenderData renderData)
    {
        //if the garbage collector is the last one to let go of it, godot frees its textures on the wrong thread and crashes
        using var target = renderData.GetRenderSceneBuffers() as RenderSceneBuffersRD;
        if (target is null || target.GetViewCount() != 1) return;
        var scene = renderData.GetRenderSceneData();
        var view = new View(scene.GetCamTransform(), scene.GetViewProjection(0), target.GetInternalSize(), Space, Engine.GetFramesDrawn());
        if (view.Size.X <= 0 || view.Size.Y <= 0) return;
        var last = _last;
        _last = view;
        if (last is not { } before || before.Frame != view.Frame - 1 || before.Size != view.Size || before.Space != view.Space)
        {
            _lastDistance = _lastAngle = 0f;
            return;
        }
        if (IsJump(before.Transform, view.Transform) || !MotionBlur.IsLoaded) return;
        //relative to the camera, so it's exact far away from the origin too
        var reprojection = before.Projection * new Projection(before.Transform.AffineInverse() * view.Transform) * view.Projection.Inverse();
        if (reprojection.X.IsFinite() && reprojection.Y.IsFinite() && reprojection.Z.IsFinite() && reprojection.W.IsFinite())
            MotionBlurDrawing.Draw(target, scene.GetCamProjection(), reprojection, view.Size, Shutter, NeedsMotionVectors);
    }

    /// <summary>
    /// Whether the camera was moved to another place, instead of just moving. A single frame without blur isn't noticed if this is wrong
    /// </summary>
    private bool IsJump(Transform3D before, Transform3D now)
    {
        var distance = before.Origin.DistanceTo(now.Origin) / Scale;
        var angle = before.Basis.GetRotationQuaternion().AngleTo(now.Basis.GetRotationQuaternion());
        var jumps = distance > 0.3f + _lastDistance * 4f || angle > 0.35f + _lastAngle * 4f;
        _lastDistance = distance;
        _lastAngle = angle;
        return jumps;
    }
}

/// <summary>
/// The compute shaders of the motion blur, see Resources/Compute/MotionBlur*.glsl
/// </summary>
public static class MotionBlurDrawing
{
    /// <summary>
    /// The longest blur to each side, as a part of the picture's height. The same as in unity
    /// </summary>
    private const float LongestBlur = 0.05f;
    /// <summary>
    /// Unity's renderer uses 10 samples
    /// </summary>
    private const int Pairs = 5;
    private const int BlockSize = 8;
    private const float MiddlePreference = 1.01f;

    [StructLayout(LayoutKind.Sequential)]
    private struct VelocityParameters
    {
        public Projection Reprojection;
        public Vector2I Size;
        public float Limit, Scale, Near, Far;
        public int Orthographic, HasVelocity;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct TileParameters
    {
        public Vector2I Size;
        public int Step, Count, Offset;
        public float Preference;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ApplyParameters
    {
        public Vector2I Size;
        public int TileSize, Pairs;
    }

    private static readonly StringName Context = "motion_blur", ColorName = "color", MovementName = "movement", BlocksName = "blocks", TilesName = "tiles", NeighborsName = "neighbors";

    private static (Rid shader, Rid pipeline) _velocity, _tiles, _apply;
    private static Rid _linear, _nearest;

    public static void LoadShaders()
    {
        try
        {
            _velocity = SplatShaders.LoadCompute("MotionBlurVelocity");
            _tiles = SplatShaders.LoadCompute("MotionBlurTiles");
            _apply = SplatShaders.LoadCompute("MotionBlurApply");
            _nearest = SafeCalls.Call(new RDSamplerState(), i => SplatShaders.Device.SamplerCreate(i));
            _linear = SafeCalls.Call(new RDSamplerState { MinFilter = Device.SamplerFilter.Linear, MagFilter = Device.SamplerFilter.Linear }, i => SplatShaders.Device.SamplerCreate(i));
        }
        catch (Exception ex)
        {
            GD.PrintErr($"There's no motion blur: {ex}");
            throw;
        }
    }

    /// <summary>
    /// Only for closing
    /// </summary>
    public static void Free(Task loading)
    {
        try
        {
            loading.Wait(5000);
        }
        catch (AggregateException)
        {
            //already printed
        }
        foreach (var item in (Rid[])[_velocity.shader, _tiles.shader, _apply.shader, _nearest, _linear])
            if (item.IsValid) SplatShaders.Device.FreeRid(item);
    }

    /// <param name="reprojection">From the clip space of this frame to the one of the last</param>
    /// <param name="shutter">In frames</param>
    /// <param name="hasVelocity">Whether godot has drawn how the objects move</param>
    public static void Draw(RenderSceneBuffersRD target, Projection projection, Projection reprojection, Vector2I size, float shutter, bool hasVelocity)
    {
        var limit = (int)(size.Y * LongestBlur);
        if (limit < 1) return;
        var blocksPerTile = (limit - 1) / BlockSize + 1;
        var tileSize = blocksPerTile * BlockSize;
        var blocks = GetCount(size, BlockSize);
        var tiles = GetCount(size, tileSize);

        Rid Create(StringName name, Device.DataFormat format, Vector2I textureSize) => target.CreateTexture(Context, name, format,
            (uint)(Device.TextureUsageBits.StorageBit | Device.TextureUsageBits.SamplingBit), Device.TextureSamples.Samples1, textureSize, 1, 1, true, false);
        var colorCopy = Create(ColorName, Device.DataFormat.R16G16B16A16Sfloat, size);
        var movement = Create(MovementName, Device.DataFormat.R16G16B16A16Sfloat, size);
        var blockTexture = Create(BlocksName, Device.DataFormat.R16G16Sfloat, blocks);
        var tileTexture = Create(TilesName, Device.DataFormat.R16G16Sfloat, tiles);
        var neighborTexture = Create(NeighborsName, Device.DataFormat.R16G16Sfloat, tiles);
        var color = target.GetColorLayer(0);
        var depth = target.GetDepthLayer(0);

        var device = SplatShaders.Device;
        var list = device.ComputeListBegin();
        var parameters = new VelocityParameters
        {
            Reprojection = reprojection, Size = size, Limit = limit,
            Scale = shutter * 0.5f, //half of it to each side
            Near = projection.GetZNear(), Far = projection.GetZFar(), Orthographic = projection.IsOrthogonal() ? 1 : 0, HasVelocity = hasVelocity ? 1 : 0,
        };
        Dispatch(list, _velocity, size, parameters, [Read(0, color), Read(1, depth), Read(2, hasVelocity ? target.GetVelocityLayer(0) : depth), Write(3, colorCopy), Write(4, movement), Write(5, blockTexture)]);
        device.ComputeListAddBarrier(list);
        Dispatch(list, _tiles, tiles, new TileParameters { Size = tiles, Step = blocksPerTile, Count = blocksPerTile, Preference = 1f }, [Read(0, blockTexture), Write(1, tileTexture)]);
        device.ComputeListAddBarrier(list);
        Dispatch(list, _tiles, tiles, new TileParameters { Size = tiles, Step = 1, Count = 3, Offset = -1, Preference = MiddlePreference }, [Read(0, tileTexture), Write(1, neighborTexture)]);
        device.ComputeListAddBarrier(list);
        Dispatch(list, _apply, size, new ApplyParameters { Size = size, TileSize = tileSize, Pairs = Pairs },
            [SplatShaders.Uniform(0, _linear, colorCopy), Read(1, movement), Read(2, neighborTexture), Write(3, color)]);
        if (QaMode.Enabled && QaMotionBlur.Wanted && target.GetRenderTarget() == RenderingServer.ViewportGetRenderTarget(Main.Instance.GetViewport().GetViewportRid())) Keep();
        device.ComputeListEnd();
        return;

        void Keep()
        {
            var kept = Array.ConvertAll(QaMotionBlur.Names, name => target.CreateTexture(QaMotionBlur.Context, name, Device.DataFormat.R16G16B16A16Sfloat,
                (uint)(Device.TextureUsageBits.StorageBit | Device.TextureUsageBits.SamplingBit | Device.TextureUsageBits.CanCopyFromBit), Device.TextureSamples.Samples1, size, 1, 1, true, false));
            for (var i = 0; i < 2; i++)
            {
                device.ComputeListAddBarrier(list);
                var withObjects = i == 1 && hasVelocity;
                Dispatch(list, _velocity, size, parameters with { HasVelocity = withObjects ? 1 : 0 },
                    [Read(0, i == 0 ? color : colorCopy), Read(1, depth), Read(2, withObjects ? target.GetVelocityLayer(0) : depth), Write(3, kept[i == 0 ? 0 : 3]), Write(4, kept[i == 0 ? 1 : 2]), Write(5, blockTexture)]);
            }
            QaMotionBlur.Size = size;
            QaMotionBlur.Textures = kept;
            QaMotionBlur.Wanted = false;
        }
    }

    private static Vector2I GetCount(Vector2I size, int part) => new((size.X + part - 1) / part, (size.Y + part - 1) / part);
    private static RDUniform Read(int binding, Rid texture) => SplatShaders.Uniform(binding, _nearest, texture);
    private static RDUniform Write(int binding, Rid texture) => SplatShaders.Uniform(binding, texture, Device.UniformType.Image);

    private static void Dispatch<T>(long list, (Rid shader, Rid pipeline) program, Vector2I size, T parameters, global::Godot.Collections.Array<RDUniform> uniforms) where T : unmanaged
    {
        var device = SplatShaders.Device;
        var set = SafeCalls.Call(uniforms, i => UniformSetCacheRD.GetCache(program.shader, 0, i));
        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in parameters));
        device.ComputeListBindComputePipeline(list, program.pipeline);
        device.ComputeListBindUniformSet(list, set, 0);
        device.ComputeListSetPushConstant(list, bytes, (uint)bytes.Length);
        device.ComputeListDispatch(list, SplatShaders.Groups(size.X, 8), SplatShaders.Groups(size.Y, 8), 1);
    }
}
