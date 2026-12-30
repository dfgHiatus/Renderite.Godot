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
/// Screen space reflections that look like the ones of unity's post processing stack, with the settings of unity's renderer: the Medium
/// preset. Only opaque standard materials get them, the ones unity draws deferred. Godot's own effect isn't used, it can't leave out
/// materials, and unity's reflections fade out and blur differently.
/// The materials keep the probes' reflections separate while any camera uses this, see ResoniteSurfaceData.gdshaderinc
/// </summary>
public static class ScreenReflections
{
    public static readonly StringName ParameterName = "renderite_surface_data";

    private static readonly HashSet<Rid> Cameras = [];
    private static ScreenReflectionsEffect _effect;
    private static bool _enabled;

    /// <summary>
    /// Only for cameras with a perspective projection, unity doesn't use deferred rendering for others. Main thread only
    /// </summary>
    public static void Set(Rid camera, bool enabled)
    {
        if (SplatShaders.Device is null) return;
        if (enabled ? !Cameras.Add(camera) : !Cameras.Remove(camera)) return;
        if (enabled) _effect ??= new ScreenReflectionsEffect();
        CameraEffects.Set(camera, CameraEffect.Reflections, enabled ? _effect : null);
        if (_enabled == Cameras.Count > 0) return;
        _enabled = !_enabled;
        RenderingServer.GlobalShaderParameterSet(ParameterName, _enabled);
    }

    /// <summary>
    /// Only for closing
    /// </summary>
    public static void Free()
    {
        foreach (var camera in Cameras.ToArray()) Set(camera, false);
        _effect?.Dispose();
        _effect = null;
        if (!ScreenReflectionsEffect.Sampler.IsValid) return;
        SplatShaders.Device.FreeRid(ScreenReflectionsEffect.Sampler);
        ScreenReflectionsEffect.Sampler = new Rid();
    }
}

public partial class ScreenReflectionsEffect : CompositorEffect
{
    private static readonly Lazy<(Rid shader, Rid pipeline)[]> Shaders = new(() =>
        new[] { "ReflectionsTrace", "ReflectionsHistory", "ReflectionsBlur", "ReflectionsComposite" }.Select(SplatShaders.LoadCompute).ToArray());
    private static readonly Lazy<Task> Loading = new(() => Task.Run(() =>
    {
        try
        {
            _ = Shaders.Value;
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Can't draw screen space reflections: {ex}");
            throw;
        }
    }));

    private const Device.DataFormat Format = Device.DataFormat.R16G16B16A16Sfloat;
    private const int GroupSize = 8;
    private static readonly StringName ForwardContext = "forward_clustered", SpecularName = "specular", NormalName = "normal_roughness";
    private static readonly StringName Context = "screen_reflections", TracedName = "traced", HistoryName = "history", ResultName = "result", BlurName = "blur";
    internal static Rid Sampler;

    public ScreenReflectionsEffect()
    {
        _ = Loading.Value; //compiling them can take a while, the reflections appear later
        EffectCallbackType = EffectCallbackTypeEnum.PostSky; //godot copies the picture for filters after this
        NeedsSeparateSpecular = true;
        NeedsNormalRoughness = true;
        NeedsMotionVectors = true;
    }

    /// <summary>
    /// The same layout as in the shaders
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Parameters
    {
        public Vector4 Projection;
        public Vector2 DepthProjection;
        public Vector2 ScreenSize;
        public float SizeOrLevels;
        public Vector3 Padding;
    }

    public override void _RenderCallback(int effectCallbackType, RenderData renderData)
    {
        using var target = renderData.GetRenderSceneBuffers() as RenderSceneBuffersRD;
        if (target is null || !target.HasTexture(ForwardContext, SpecularName) || !target.HasTexture(ForwardContext, NormalName)) return;
        //none of our cameras use multisampling, unity's deferred rendering can't either
        if (target.GetMsaa3D() is not RenderingServer.ViewportMsaa.Disabled) return;
        if (!Loading.Value.IsCompletedSuccessfully) return;
        var screen = target.GetInternalSize();
        if (screen.X <= 0 || screen.Y <= 0) return;
        if (!Sampler.IsValid)
            Sampler = SafeCalls.Call(new RDSamplerState { MinFilter = Device.SamplerFilter.Linear, MagFilter = Device.SamplerFilter.Linear, MipFilter = Device.SamplerFilter.Linear, MaxLod = 16f }, i => SplatShaders.Device.SamplerCreate(i));

        //half of the power of two that's nearest to the height
        var height = Mathf.Min(screen.X, screen.Y);
        var power = Mathf.NearestPo2(height);
        if (power - height >= height - power / 2) power /= 2;
        var size = Mathf.Max(power / 2, 16);
        var levels = Mathf.Max(System.Numerics.BitOperations.Log2((uint)size) - 3, 1);

        var views = target.GetViewCount();
        const Device.TextureUsageBits usage = Device.TextureUsageBits.SamplingBit | Device.TextureUsageBits.StorageBit | Device.TextureUsageBits.CanCopyFromBit | Device.TextureUsageBits.CanCopyToBit;
        Vector2I square = new(size, size);
        //they're freed with the buffers, which godot creates again if the size changes
        var hasHistory = target.HasTexture(Context, HistoryName);
        void Create(StringName name, Vector2I textureSize, int mipmaps) =>
            target.CreateTexture(Context, name, Format, (uint)usage, Device.TextureSamples.Samples1, textureSize, views, (uint)mipmaps, true, false);
        Create(TracedName, square, 1);
        Create(HistoryName, square, 1);
        Create(ResultName, square, levels + 1);
        Create(BlurName, new Vector2I(size / 2, size), levels);

        var scene = renderData.GetRenderSceneData();
        for (var view = 0u; view < views; view++)
        {
            //seen from the eye instead of the head
            var projection = scene.GetViewProjection(view) * new Projection(new Transform3D(Basis.Identity, scene.GetViewEyeOffset(view)));
            var parameters = new Parameters
            {
                Projection = new Vector4(projection.X.X, projection.Z.X, projection.Y.Y, projection.Z.Y),
                DepthProjection = new Vector2(projection.Z.Z, projection.W.Z),
                ScreenSize = screen,
                SizeOrLevels = size,
            };
            Rid Own(StringName name, int mipmap = 0, int count = 1) => target.GetTextureSlice(Context, name, view, (uint)mipmap, 1, (uint)count);
            Rid color = target.GetColorLayer(view), depth = target.GetDepthLayer(view), velocity = target.GetVelocityLayer(view);
            Rid specular = target.GetTextureSlice(ForwardContext, SpecularName, view, 0, 1, 1), normal = target.GetTextureSlice(ForwardContext, NormalName, view, 0, 1, 1);

            Dispatch(0, square, ToConstants(parameters), [color, specular, depth, normal], [Own(TracedName)]);
            Dispatch(1, square, [(uint)size, hasHistory ? 1u : 0u, 0, 0], [Own(TracedName), Own(HistoryName), velocity], [Own(ResultName)]);
            SplatShaders.Device.TextureCopy(Own(ResultName), Own(HistoryName), Vector3.Zero, Vector3.Zero, new Vector3(size, size, 1), 0, 0, 0, 0);
            for (var i = 0; i < levels; i++)
            {
                Vector2I half = new(size >> (i + 1), size >> i), result = new(half.X, half.X);
                Dispatch(2, half, [(uint)half.X, (uint)half.Y, 1, 0], [Own(ResultName, i)], [Own(BlurName, i)]);
                Dispatch(2, result, [(uint)result.X, (uint)result.Y, 0, 1], [Own(BlurName, i)], [Own(ResultName, i + 1)]);
            }
            Dispatch(3, screen, ToConstants(parameters with { SizeOrLevels = levels }), [depth, normal, Own(ResultName, 0, levels + 1)], [color, specular]);
        }
    }
    private static uint[] ToConstants(Parameters parameters) => MemoryMarshal.Cast<Parameters, uint>(new[] { parameters }).ToArray();

    /// <summary>
    /// The textures are the first bindings of the shader, the images it writes to the last ones
    /// </summary>
    private static void Dispatch(int index, Vector2I size, ReadOnlySpan<uint> constants, Rid[] textures, Rid[] images)
    {
        var device = SplatShaders.Device;
        var (shader, pipeline) = Shaders.Value[index];
        var uniforms = new global::Godot.Collections.Array<RDUniform>();
        foreach (var texture in textures) uniforms.Add(SplatShaders.Uniform(uniforms.Count, Sampler, texture));
        foreach (var image in images) uniforms.Add(SplatShaders.Uniform(uniforms.Count, image, Device.UniformType.Image));
        var set = SafeCalls.Call(uniforms, i => UniformSetCacheRD.GetCache(shader, 0, i));
        var list = device.ComputeListBegin();
        device.ComputeListBindComputePipeline(list, pipeline);
        device.ComputeListBindUniformSet(list, set, 0);
        SplatShaders.PushConstants(list, constants);
        device.ComputeListDispatch(list, SplatShaders.Groups(size.X, GroupSize), SplatShaders.Groups(size.Y, GroupSize), 1);
        device.ComputeListEnd();
    }
}
