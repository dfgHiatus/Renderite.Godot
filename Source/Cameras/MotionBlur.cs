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
/// Unity's motion blur. Godot has none, so it's two compositor effects, at the same times as in unity: before the transparent objects one finds
/// out how everything moves (so they're blurred like what's behind them), after them and before bloom the other one blurs the picture. Cameras
/// without it have no effects, so it costs nothing then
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
    public static bool HasObjects = true;

    private static readonly Dictionary<Rid, MotionBlurEffect> Effects = new();
    /// <summary>
    /// Whether any camera needs to know how objects move
    /// </summary>
    public static bool NeedsObjects => HasObjects && Effects.Count > 0;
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
            CameraEffects.Set(camera, CameraEffect.MotionBlurVelocity, effect.Velocity);
            CameraEffects.Set(camera, CameraEffect.MotionBlur, effect);
        }
        effect.Velocity.Shutter = shutter;
        if (effect.Velocity.NeedsMotionVectors != HasObjects) effect.Velocity.NeedsMotionVectors = HasObjects;
        effect.Velocity.Scale = scale > 0f && float.IsFinite(scale) ? scale : 1f;
        effect.Velocity.Space = space;
    }
    /// <summary>
    /// The shaders are compiled in the background the first time, the picture just isn't blurred until then
    /// </summary>
    public static bool IsLoaded => Loading.IsValueCreated && Loading.Value.IsCompletedSuccessfully;

    public static void Remove(Rid camera)
    {
        if (!Effects.Remove(camera, out var effect)) return;
        CameraEffects.Set(camera, CameraEffect.MotionBlurVelocity, null);
        CameraEffects.Set(camera, CameraEffect.MotionBlur, null);
        effect.Velocity.Dispose();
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
/// Finds out how far everything one camera sees has moved
/// </summary>
public partial class MotionBlurVelocityEffect : CompositorEffect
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
    private Vector3 _lastMove;
    private Quaternion _lastTurn = Quaternion.Identity;
    /// <summary>
    /// The frame that has something to blur
    /// </summary>
    public int ReadyFrame { get; private set; } = -1;

    public MotionBlurVelocityEffect()
    {
        EffectCallbackType = EffectCallbackTypeEnum.PreTransparent;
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
            _lastMove = Vector3.Zero;
            _lastTurn = Quaternion.Identity;
            return;
        }
        if (IsJump(before.Transform, view.Transform) || !MotionBlur.IsLoaded) return;
        //relative to the camera, so it's exact far away from the origin too
        var reprojection = before.Projection * new Projection(before.Transform.AffineInverse() * view.Transform) * view.Projection.Inverse();
        if (reprojection.X.IsFinite() && reprojection.Y.IsFinite() && reprojection.Z.IsFinite() && reprojection.W.IsFinite())
        {
            MotionBlurDrawing.DrawVelocity(target, scene.GetCamProjection(), reprojection, view.Size, Shutter, NeedsMotionVectors);
            ReadyFrame = view.Frame;
        }
    }

    /// <summary>
    /// Whether the camera was moved to another place, instead of just moving. A single frame without blur isn't noticed if this is wrong
    /// </summary>
    private bool IsJump(Transform3D before, Transform3D now)
    {
        //compared to the last movement, so fast ones are only left out in the frame they start
        var move = (now.Origin - before.Origin) / Scale;
        var turn = (now.Basis.GetRotationQuaternion() * before.Basis.GetRotationQuaternion().Inverse()).Normalized();
        var jumps = move.DistanceTo(_lastMove) > 0.3f + _lastMove.Length() || turn.AngleTo(_lastTurn) > 0.35f + _lastTurn.AngleTo(Quaternion.Identity);
        _lastMove = move;
        _lastTurn = turn;
        return jumps;
    }
}

/// <summary>
/// Blurs the picture of one camera
/// </summary>
public partial class MotionBlurEffect : CompositorEffect
{
    public readonly MotionBlurVelocityEffect Velocity = new();

    public MotionBlurEffect() => EffectCallbackType = EffectCallbackTypeEnum.PostTransparent;

    public override void _RenderCallback(int effectCallbackType, RenderData renderData)
    {
        if (Velocity.ReadyFrame != Engine.GetFramesDrawn()) return;
        using var target = renderData.GetRenderSceneBuffers() as RenderSceneBuffersRD;
        if (target is not null) MotionBlurDrawing.Blur(target, target.GetInternalSize());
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
        public float Limit, Scale;
        public Vector2 DepthRow;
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

    private static (Rid shader, Rid pipeline) _velocity, _tiles, _copy, _apply;
    private static Rid _linear, _nearest;

    public static void LoadShaders()
    {
        try
        {
            _velocity = SplatShaders.LoadCompute("MotionBlurVelocity");
            _tiles = SplatShaders.LoadCompute("MotionBlurTiles");
            _copy = SplatShaders.LoadCompute("MotionBlurCopy");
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
        foreach (var item in (Rid[])[_velocity.shader, _tiles.shader, _copy.shader, _apply.shader, _nearest, _linear])
            if (item.IsValid) SplatShaders.Device.FreeRid(item);
    }

    private const Device.DataFormat ColorFormat = Device.DataFormat.R16G16B16A16Sfloat, VectorFormat = Device.DataFormat.R16G16Sfloat;
    private static Rid Create(RenderSceneBuffersRD target, StringName name, Device.DataFormat format, Vector2I size) => target.CreateTexture(Context, name, format,
        (uint)(Device.TextureUsageBits.StorageBit | Device.TextureUsageBits.SamplingBit), Device.TextureSamples.Samples1, size, 1, 1, true, false);

    /// <summary>
    /// The longest blur to each side in pixels, and the size of the tiles that share a direction, which is at least that
    /// </summary>
    private static (int limit, int blocksPerTile) GetReach(Vector2I size)
    {
        var limit = Math.Max((int)(size.Y * LongestBlur), 1);
        return (limit, (limit - 1) / BlockSize + 1);
    }

    /// <param name="reprojection">From the clip space of this frame to the one of the last</param>
    /// <param name="shutter">In frames</param>
    /// <param name="hasVelocity">Whether godot has drawn how the objects move</param>
    public static void DrawVelocity(RenderSceneBuffersRD target, Projection projection, Projection reprojection, Vector2I size, float shutter, bool hasVelocity)
    {
        var (limit, blocksPerTile) = GetReach(size);
        var tiles = GetCount(size, blocksPerTile * BlockSize);
        var movement = Create(target, MovementName, ColorFormat, size);
        var blockTexture = Create(target, BlocksName, VectorFormat, GetCount(size, BlockSize));
        var tileTexture = Create(target, TilesName, VectorFormat, tiles);
        var neighborTexture = Create(target, NeighborsName, VectorFormat, tiles);
        var depth = target.GetDepthLayer(0);

        var device = SplatShaders.Device;
        var list = device.ComputeListBegin();
        void Velocity(Rid result, bool withObjects)
        {
            Dispatch(list, _velocity, size, new VelocityParameters
            {
                Reprojection = reprojection, Size = size, Limit = limit,
                Scale = shutter * 0.5f, //half of it to each side
                DepthRow = new Vector2(projection.Z.Z, projection.W.Z), //GetZNear and GetZFar are wrong for it, it's already converted for vulkan
                Orthographic = projection.IsOrthogonal() ? 1 : 0, HasVelocity = withObjects ? 1 : 0,
            }, [Read(0, depth), Read(1, withObjects ? target.GetVelocityLayer(0) : depth), Write(2, result), Write(3, blockTexture)]);
            device.ComputeListAddBarrier(list);
        }
        if (QaMotionBlur.IsWanted(target))
        {
            QaMotionBlur.DepthRow = new Vector2(projection.Z.Z, projection.W.Z);
            Velocity(QaMotionBlur.Keep(target, QaMotionBlur.CameraName, size), false);
        }
        Velocity(movement, hasVelocity);
        Dispatch(list, _tiles, tiles, new TileParameters { Size = tiles, Step = blocksPerTile, Count = blocksPerTile, Preference = 1f }, [Read(0, blockTexture), Write(1, tileTexture)]);
        device.ComputeListAddBarrier(list);
        Dispatch(list, _tiles, tiles, new TileParameters { Size = tiles, Step = 1, Count = 3, Offset = -1, Preference = MiddlePreference }, [Read(0, tileTexture), Write(1, neighborTexture)]);
        device.ComputeListEnd();
    }

    public static void Blur(RenderSceneBuffersRD target, Vector2I size)
    {
        var colorCopy = Create(target, ColorName, ColorFormat, size);
        var movement = target.GetTextureSlice(Context, MovementName, 0, 0, 1, 1);
        var color = target.GetColorLayer(0);
        var device = SplatShaders.Device;
        var list = device.ComputeListBegin();
        void Copy(Rid from, Rid to)
        {
            Dispatch(list, _copy, size, 0, [Read(0, from), Write(1, to)]);
            device.ComputeListAddBarrier(list);
        }
        Copy(color, colorCopy);
        Dispatch(list, _apply, size, new ApplyParameters { Size = size, TileSize = GetReach(size).blocksPerTile * BlockSize, Pairs = Pairs },
            [SplatShaders.Uniform(0, _linear, colorCopy), Read(1, movement), Read(2, target.GetTextureSlice(Context, NeighborsName, 0, 0, 1, 1)), Write(3, color)]);
        if (QaMotionBlur.IsWanted(target))
        {
            device.ComputeListAddBarrier(list);
            Copy(colorCopy, QaMotionBlur.Keep(target, QaMotionBlur.InputName, size));
            Copy(color, QaMotionBlur.Keep(target, QaMotionBlur.ResultName, size));
            Copy(movement, QaMotionBlur.Keep(target, QaMotionBlur.ObjectsName, size));
        }
        device.ComputeListEnd();
    }

    private static Vector2I GetCount(Vector2I size, int part) => new((size.X + part - 1) / part, (size.Y + part - 1) / part);
    private static RDUniform Read(int binding, Rid texture) => SplatShaders.Uniform(binding, _nearest, texture);
    private static RDUniform Write(int binding, Rid texture) => SplatShaders.Uniform(binding, texture, Device.UniformType.Image);

    private static void Dispatch<T>(long list, (Rid shader, Rid pipeline) program, Vector2I size, T parameters, global::Godot.Collections.Array<RDUniform> uniforms) where T : unmanaged
    {
        var device = SplatShaders.Device;
        var set = SafeCalls.Call(uniforms, i => UniformSetCacheRD.GetCache(program.shader, 0, i));
        //otherwise they pile up until the garbage collector runs
        foreach (var uniform in uniforms) uniform.Dispose();
        ((global::Godot.Collections.Array)uniforms).Dispose();
        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in parameters));
        device.ComputeListBindComputePipeline(list, program.pipeline);
        device.ComputeListBindUniformSet(list, set, 0);
        if (parameters is not 0) device.ComputeListSetPushConstant(list, bytes, (uint)bytes.Length); //0 for shaders without any
        device.ComputeListDispatch(list, SplatShaders.Groups(size.X, 8), SplatShaders.Groups(size.Y, 8), 1);
    }
}
