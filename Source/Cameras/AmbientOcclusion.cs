using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Godot;
using Renderite.Godot.Source.Helpers;
using Renderite.Godot.Source.Splats;
using Device = Godot.RenderingDevice;

namespace Renderite.Godot.Source.Cameras;

/// <summary>
/// Darkens corners and gaps. Godot's own effect only affects ambient light, but unity's renderer multiplies the finished picture of
/// everything opaque, before transparent objects, so this does the same with the same formulas (Resources/Compute/Ao*.glsl).
/// Opaque materials with a queue above 2500 (Unlit) aren't there yet in unity at that moment, SplatMarks tells which those are
/// </summary>
public static class AmbientOcclusion
{
    /// <summary>
    /// What cameras in worlds and photos have in unity, they don't follow the user's setting
    /// </summary>
    public const float CameraIntensity = 1f;

    /// <summary>
    /// Used instead of the user's setting while it isn't null, only for tests
    /// </summary>
    public static float? TestIntensity;

    private static readonly Dictionary<Rid, AmbientOcclusionEffect> Effects = new();
    /// <summary>
    /// The cameras that need marked surfaces. A single picture isn't worth that, it takes a while and changes shaders
    /// </summary>
    private static readonly HashSet<Rid> Lasting = [];
    private static Rid _main;

    /// <param name="intensity">0 to 1, 0 removes it</param>
    /// <param name="isMain">The user's own view, unity blurs that less</param>
    /// <param name="isPicture">Only for one frame</param>
    public static void Set(Rid camera, float intensity, bool isMain = false, bool isPicture = false)
    {
        if (isMain && _main != camera)
        {
            Remove(_main); //the other one of VR and desktop mode, which wouldn't follow the setting anymore
            _main = camera;
        }
        if (!AmbientOcclusionEffect.IsSupported || !(intensity > 1e-4f))
        {
            Remove(camera);
            return;
        }
        if (!isPicture && Lasting.Add(camera)) SplatMarks.SetNeeded(CameraEffect.AmbientOcclusion, true);
        if (!Effects.TryGetValue(camera, out var effect))
        {
            AmbientOcclusionEffect.StartLoading();
            Effects[camera] = effect = new AmbientOcclusionEffect { MustDraw = isPicture };
            CameraEffects.Set(camera, CameraEffect.AmbientOcclusion, effect);
        }
        effect.Intensity = Mathf.Min(intensity, 1f);
        effect.BlurPasses = isMain ? 2 : 4;
    }

    /// <summary>
    /// Call this before the camera is freed
    /// </summary>
    public static void Remove(Rid camera)
    {
        if (Lasting.Remove(camera) && Lasting.Count == 0) SplatMarks.SetNeeded(CameraEffect.AmbientOcclusion, false);
        if (!Effects.Remove(camera, out var effect)) return;
        CameraEffects.Set(camera, CameraEffect.AmbientOcclusion, null);
        effect.Dispose();
    }
}

public partial class AmbientOcclusionEffect : CompositorEffect
{
    public static bool IsSupported => SplatShaders.Device is not null;

    public float Intensity;
    public int BlurPasses;
    /// <summary>
    /// Waits for the shaders the first time, instead of leaving it out until they're compiled
    /// </summary>
    public bool MustDraw;

    /// <summary>
    /// The same as in AoCommon.glslinc
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Parameters
    {
        public Vector4 ViewFromUv;
        public Vector4 DepthScale;
        public Vector2 Size;
        public float PixelsPerMeter;
        public float Intensity;
        public Vector2 Direction;
        public Vector2 Padding;
    }

    private static readonly StringName Context = "ambient_occlusion", DepthName = "depth", ClosestName = "closest_depth", OcclusionName = "occlusion", BlurName = "blur";
    /// <summary>
    /// The largest radius needs level 4
    /// </summary>
    private const int ClosestLevels = 6;

    private static readonly Lazy<(Rid shader, Rid pipeline)> DepthShader = new(() => SplatShaders.LoadCompute("AoDepth"));
    private static readonly Lazy<(Rid shader, Rid pipeline)> OcclusionShader = new(() => SplatShaders.LoadCompute("AoOcclusion"));
    private static readonly Lazy<(Rid shader, Rid pipeline)> BlurShader = new(() => SplatShaders.LoadCompute("AoBlur"));
    private static readonly Lazy<Rid> MarksShader = new(() => SplatShaders.Load("AoMarks")), ApplyShader = new(() => SplatShaders.Load("AoApply"));
    private static readonly Lazy<Task> Loading = new(() => Task.Run(() =>
        _ = (DepthShader.Value, OcclusionShader.Value, BlurShader.Value, MarksShader.Value, ApplyShader.Value)));
    public static void StartLoading() => _ = Loading.Value;

    private static readonly Dictionary<long, Rid> MarksPipelines = new(), ApplyPipelines = new();
    private static Rid _nearest, _linear;
    private static bool _failed;

    public AmbientOcclusionEffect()
    {
        //before the sky is finished would be too early, and later godot has already copied the picture for materials that read it
        EffectCallbackType = EffectCallbackTypeEnum.PostSky;
    }

    public override void _RenderCallback(int effectCallbackType, RenderData renderData)
    {
        if (_failed || (!MustDraw && !Loading.Value.IsCompleted)) return;
        try
        {
            Draw(renderData);
        }
        catch (Exception ex)
        {
            _failed = true; //otherwise it would be printed every frame
            GD.PrintErr($"Can't draw ambient occlusion: {ex}");
        }
    }

    private void Draw(RenderData renderData)
    {
        //see SplatDrawing.Draw
        using var target = renderData.GetRenderSceneBuffers() as RenderSceneBuffersRD;
        //nothing uses multisampling, and the marks would have to be resolved for it
        if (target is null || target.GetMsaa3D() is not RenderingServer.ViewportMsaa.Disabled) return;
        var size = target.GetInternalSize();
        if (size.X < 8 || size.Y < 8) return;
        var scene = renderData.GetRenderSceneData();

        var device = SplatShaders.Device;
        if (!_nearest.IsValid)
        {
            _nearest = SafeCalls.Call(new RDSamplerState { MagFilter = Device.SamplerFilter.Nearest, MinFilter = Device.SamplerFilter.Nearest, MipFilter = Device.SamplerFilter.Nearest }, i => device.SamplerCreate(i));
            _linear = SafeCalls.Call(new RDSamplerState { MagFilter = Device.SamplerFilter.Linear, MinFilter = Device.SamplerFilter.Linear }, i => device.SamplerCreate(i));
        }

        var views = target.GetViewCount();
        var half = size / 2;
        const uint sampled = (uint)(Device.TextureUsageBits.SamplingBit | Device.TextureUsageBits.StorageBit);
        var levels = Mathf.Min(ClosestLevels, Mathf.FloorToInt(Mathf.Log(Mathf.Min(half.X, half.Y)) / Mathf.Log(2f)) + 1);
        target.CreateTexture(Context, DepthName, Device.DataFormat.R32Sfloat, sampled | (uint)Device.TextureUsageBits.ColorAttachmentBit, Device.TextureSamples.Samples1, size, views, 1, true, false);
        target.CreateTexture(Context, ClosestName, Device.DataFormat.R32Sfloat, sampled, Device.TextureSamples.Samples1, half, views, (uint)levels, true, false);
        target.CreateTexture(Context, OcclusionName, Device.DataFormat.R16G16Sfloat, sampled, Device.TextureSamples.Samples1, half, views, 1, true, false);
        target.CreateTexture(Context, BlurName, Device.DataFormat.R16G16Sfloat, sampled, Device.TextureSamples.Samples1, half, views, 1, true, false);

        for (var view = 0u; view < views; view++)
        {
            var parameters = GetParameters(scene.GetViewProjection(view), size);
            var depth = target.GetTextureSlice(Context, DepthName, view, 0, 1, 1);
            var occlusion = target.GetTextureSlice(Context, OcclusionName, view, 0, 1, 1);
            var blur = target.GetTextureSlice(Context, BlurName, view, 0, 1, 1);
            var sceneDepth = target.GetDepthLayer(view);

            Dispatch(DepthShader.Value, parameters, size, SplatShaders.Uniform(0, _nearest, sceneDepth), SplatShaders.Uniform(1, depth, Device.UniformType.Image));
            if (SplatMarks.Enabled) DrawFullscreen(MarksPipelines, MarksShader.Value, SafeCalls.GetFramebuffer(depth, sceneDepth), true, parameters);
            var source = depth;
            for (var level = 0; level < levels; level++)
            {
                var result = target.GetTextureSlice(Context, ClosestName, view, (uint)level, 1, 1);
                parameters.Direction = new Vector2(level + 1, 0f);
                Dispatch(DepthShader.Value, parameters, new Vector2I(Mathf.Max(half.X >> level, 1), Mathf.Max(half.Y >> level, 1)),
                    SplatShaders.Uniform(0, _nearest, source), SplatShaders.Uniform(1, result, Device.UniformType.Image));
                source = result;
            }

            Dispatch(OcclusionShader.Value, parameters, half, SplatShaders.Uniform(0, _nearest, depth),
                SplatShaders.Uniform(1, _nearest, target.GetTextureSlice(Context, ClosestName, view, 0, 1, (uint)levels)), SplatShaders.Uniform(2, occlusion, Device.UniformType.Image));
            for (var i = 0; i < BlurPasses; i++)
            {
                parameters.Direction = Vector2.Right;
                Dispatch(BlurShader.Value, parameters, half, SplatShaders.Uniform(0, _linear, occlusion), SplatShaders.Uniform(1, blur, Device.UniformType.Image));
                parameters.Direction = Vector2.Down;
                Dispatch(BlurShader.Value, parameters, half, SplatShaders.Uniform(0, _linear, blur), SplatShaders.Uniform(1, occlusion, Device.UniformType.Image));
            }

            DrawFullscreen(ApplyPipelines, ApplyShader.Value, SafeCalls.GetFramebuffer(target.GetColorLayer(view), sceneDepth), false, parameters,
                SplatShaders.Uniform(0, _nearest, depth), SplatShaders.Uniform(1, _nearest, occlusion));
        }
    }

    private Parameters GetParameters(Projection projection, Vector2I size)
    {
        //godot's is already converted for vulkan: the depth is 1 at the near plane, and y can point down
        var orthographic = projection.W.W != 0f;
        float near, far;
        var pixels = size.Y * Mathf.Abs(projection.Y.Y);
        Vector2 slope, center = Vector2.Zero;
        if (orthographic)
        {
            //unity's effect calculates distances as if it was a perspective with the camera's field of view, which nobody can see
            //for such a camera, so it's nearly invisible there. this is the default one
            far = projection.W.Z / projection.Z.Z;
            near = (projection.W.Z - 1f) / projection.Z.Z;
            var tangent = Mathf.Tan(Mathf.DegToRad(60f) * 0.5f);
            slope = new Vector2(tangent * size.X / size.Y, tangent);
            pixels *= 2f / 8f;
        }
        else
        {
            far = projection.W.Z / projection.Z.Z;
            near = projection.W.Z / (1f + projection.Z.Z);
            slope = new Vector2(1f / Mathf.Abs(projection.X.X), 1f / Mathf.Abs(projection.Y.Y));
            center = new Vector2(projection.Z.X, projection.Z.Y * Mathf.Sign(projection.Y.Y)); //the eyes of a headset aren't in the middle
            pixels /= 8f;
        }
        if (!(far > near) || !float.IsFinite(far)) far = 1e6f;
        return new Parameters
        {
            ViewFromUv = new Vector4(slope.X * 2f, slope.Y * 2f, slope.X * (center.X - 1f), slope.Y * (center.Y - 1f)),
            DepthScale = new Vector4(1f / near - 1f / far, 1f / far, far, 0f),
            Size = size,
            PixelsPerMeter = pixels,
            Intensity = Intensity,
        };
    }

    private static void Dispatch((Rid shader, Rid pipeline) compute, Parameters parameters, Vector2I size, params ReadOnlySpan<RDUniform> uniforms)
    {
        var device = SplatShaders.Device;
        var set = SafeCalls.GetUniformSet(compute.shader, 0, uniforms);
        var list = device.ComputeListBegin();
        device.ComputeListBindComputePipeline(list, compute.pipeline);
        device.ComputeListBindUniformSet(list, set, 0);
        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<Parameters>(in parameters));
        device.ComputeListSetPushConstant(list, bytes, (uint)bytes.Length);
        device.ComputeListDispatch(list, SplatShaders.Groups(size.X, 8), SplatShaders.Groups(size.Y, 8), 1);
        device.ComputeListEnd();
    }

    /// <param name="marked">Draws only where there's a mark, otherwise everywhere else and multiplies</param>
    private static void DrawFullscreen(Dictionary<long, Rid> pipelines, Rid shader, Rid framebuffer, bool marked, Parameters parameters, params ReadOnlySpan<RDUniform> uniforms)
    {
        var device = SplatShaders.Device;
        var list = device.DrawListBegin(framebuffer, Device.DrawFlags.DefaultAll);
        device.DrawListBindRenderPipeline(list, GetPipeline(pipelines, shader, framebuffer, marked));
        if (uniforms.Length > 0)
        {
            device.DrawListBindUniformSet(list, SafeCalls.GetUniformSet(shader, 0, uniforms), 0);
            var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<Parameters>(in parameters));
            device.DrawListSetPushConstant(list, bytes, (uint)bytes.Length);
        }
        device.DrawListDraw(list, false, 1, 3);
        device.DrawListEnd();
    }

    private static Rid GetPipeline(Dictionary<long, Rid> pipelines, Rid shader, Rid framebuffer, bool marked)
    {
        var device = SplatShaders.Device;
        var format = device.FramebufferGetFormat(framebuffer);
        if (pipelines.TryGetValue(format, out var pipeline)) return pipeline;
        var blend = new RDPipelineColorBlendState
        {
            Attachments =
            [
                new RDPipelineColorBlendStateAttachment
                {
                    EnableBlend = !marked, SrcColorBlendFactor = Device.BlendFactor.DstColor, DstColorBlendFactor = Device.BlendFactor.Zero,
                    SrcAlphaBlendFactor = Device.BlendFactor.Zero, DstAlphaBlendFactor = Device.BlendFactor.One,
                },
            ],
        };
        var compare = marked ? Device.CompareOperator.Equal : Device.CompareOperator.NotEqual;
        var depth = new RDPipelineDepthStencilState { EnableDepthTest = false, EnableDepthWrite = false, EnableStencil = true };
        depth.FrontOpCompare = depth.BackOpCompare = compare;
        depth.FrontOpReference = depth.BackOpReference = SplatMarks.Value;
        depth.FrontOpCompareMask = depth.BackOpCompareMask = 255;
        depth.FrontOpWriteMask = depth.BackOpWriteMask = 0;
        depth.FrontOpPass = depth.BackOpPass = depth.FrontOpFail = depth.BackOpFail = depth.FrontOpDepthFail = depth.BackOpDepthFail = Device.StencilOperation.Keep;
        return pipelines[format] = device.CreateRenderPipeline(shader, format, new RDPipelineMultisampleState(), depth, blend);
    }
}
