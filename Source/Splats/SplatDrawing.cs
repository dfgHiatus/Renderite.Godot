using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Godot;
using Renderite.Godot.Source.Scene;
using Renderite.Godot.Source.Helpers;
using Device = Godot.RenderingDevice;

namespace Renderite.Godot.Source.Splats;

/// <summary>
/// Draws gaussian splats after everything opaque and the sky, but before everything transparent, like unity. It's an effect of
/// godot's compositor and not a mesh, because splats are blended with each other in a texture of their own first, nearest first
/// and in sRGB. Every camera calculates and sorts them again, so they share the buffers
/// </summary>
public static class SplatDrawing
{
    public static bool IsSupported => SplatShaders.Device is not null;
    /// <summary>
    /// 65535 groups of 256 fit in one dispatch
    /// </summary>
    public const int MaxSplats = 65535 * 256;

    private const int ViewSize = 48; //View in SplatView.glsl, vec4 makes it a multiple of 16
    private const Device.DataFormat Format = Device.DataFormat.R16G16B16A16Sfloat;

    private static readonly Lazy<(Rid shader, Rid pipeline)> ViewShader = new(() => SplatShaders.LoadCompute("SplatView"));
    private static readonly Lazy<Rid> DrawShader = new(() => SplatShaders.Load("SplatDraw"));
    private static readonly Lazy<Rid> CompositeShader = new(() => SplatShaders.Load("SplatComposite"));
    private static readonly Lazy<Task> Loading = new(() => Task.Run(() =>
    {
        try
        {
            _ = (ViewShader.Value, DrawShader.Value, CompositeShader.Value);
            SplatSorter.LoadShaders();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Can't draw gaussian splats: {ex}");
            throw;
        }
    }));
    /// <summary>
    /// Compiling the shaders takes seconds the first time. Nothing waits for it, the splats just appear later
    /// </summary>
    public static void StartLoading() => _ = Loading.Value;
    private static readonly Lazy<Task> LoadingCleanUp = new(() => Task.Run(() => CompositeShader.Value));
    private static bool IsLoaded => Loading.IsValueCreated && Loading.Value.IsCompletedSuccessfully;

    /// <summary>
    /// The same layout as in SplatView.glsl
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Parameters
    {
        public Projection ViewFromObject;
        public Projection ClipFromView;
        public Vector3 CameraPosition;
        public uint SplatCount;
        public Vector2 ScreenSize;
        public float SizeScale;
        public float OpacityScale;
        public int PositionFormat;
        public int RotationFormat;
        public int ScaleFormat;
        public int ColorFormat;
        public int HarmonicsFormat;
        public int HarmonicsIndexes;
        public int ChunkCount;
        public int HarmonicsOrder;
        public int HarmonicsOnly;
        public int ColorStride;
        public int Padding0, Padding1;
    }

    /// <summary>
    /// What is needed to draw any cloud up to a size, one after another
    /// </summary>
    private class Buffers
    {
        public readonly int Capacity;
        public readonly SplatSorter Sorter;
        public readonly Rid Parameters = SplatShaders.Device.UniformBufferCreate((uint)Marshal.SizeOf<Parameters>());
        public readonly Rid Arguments = SplatShaders.CreateBuffer(16, Device.StorageBufferUsage.Indirect);
        public readonly Rid ViewSet;
        public readonly Rid DrawSet;
        private readonly Rid _views;

        public Buffers(int capacity)
        {
            Capacity = capacity;
            Sorter = new SplatSorter(capacity);
            _views = SplatShaders.CreateBuffer((long)capacity * ViewSize);
            ViewSet = SplatShaders.Device.CreateUniformSet([SplatShaders.Uniform(0, Parameters, Device.UniformType.UniformBuffer),
                SplatShaders.Uniform(1, _views), SplatShaders.Uniform(2, Sorter.Source), SplatShaders.Uniform(3, Arguments)], ViewShader.Value.shader, 1);
            DrawSet = SplatShaders.Device.CreateUniformSet([SplatShaders.Uniform(0, _views), SplatShaders.Uniform(1, Sorter.Result)], DrawShader.Value, 0);
        }
        public void Free()
        {
            Sorter.Free();
            foreach (var buffer in (Rid[])[Parameters, Arguments, _views]) SplatShaders.Device.FreeRid(buffer);
        }
    }

    private readonly record struct Drawn(GaussianSplatAsset.Data Data, Transform3D Transform, uint LayerMask, float SizeScale, float OpacityScale, int HarmonicsOrder, bool HarmonicsOnly);

    private static readonly List<Drawn> Current = [];
    private static Buffers _buffers;
    private static Rid _sampler, _placeholder;
    private static int _framesWithout;
    private static int _tooMany = int.MaxValue;

    /// <summary>
    /// Collects what the cameras of this frame draw. Call this after everything has its final transform, on the main thread
    /// </summary>
    public static void Update(ICollection<RenderSpace> spaces)
    {
        if (!IsSupported) return;
        Current.Clear();
        foreach (var space in IsLoaded ? spaces : [])
        {
            if (!space.IsActive) continue;
            foreach (var splats in space.GaussianSplats)
            {
                if (splats.Asset?.Current is not { } data || data.SplatCount >= _tooMany || !splats.Base.IsVisibleInTree()) continue;
                var state = splats.State;
                Current.Add(new Drawn(data, splats.Base.GlobalTransform, splats.Base.LayerMask, state.sizeScale, state.opacityScale, Math.Min(state.maxSHOrder, 3), state.sphericalHamornicsOnly));
            }
        }

        if (Current.Count == 0)
        {
            //the effects also clean up the marks, so they're needed until there are none
            if (SplatMarks.NeededForEffects && LoadingCleanUp.Value.IsCompletedSuccessfully)
            {
                CreatePlaceholder();
                SplatCameras.SetEnabled(true);
                SplatMarks.Set(true);
            }
            if (!SplatCameras.Enabled || ++_framesWithout < 600) return;
            //large clouds need a lot of memory and marks change shaders, that shouldn't happen every time one is hidden for a moment
            _buffers?.Free();
            _buffers = null;
            if (!SplatMarks.NeededForEffects && SplatMarks.Set(false)) SplatCameras.SetEnabled(false);
            return;
        }
        _framesWithout = 0;
        var largest = Current.Max(i => i.Data.SplatCount);
        if (_buffers is null || _buffers.Capacity < largest)
        {
            _buffers?.Free();
            _buffers = null;
            try
            {
                _buffers = new Buffers(largest);
            }
            catch (OutOfMemoryException ex)
            {
                GD.PrintErr($"Can't draw {largest} gaussian splats: {ex.Message}");
                _tooMany = largest;
                Current.Clear();
                return;
            }
        }
        CreatePlaceholder();
        SplatCameras.SetEnabled(true);
        SplatMarks.Set(true);
    }
    private static void CreatePlaceholder()
    {
        if (_sampler.IsValid) return;
        _sampler = SafeCalls.Call(new RDSamplerState(), i => SplatShaders.Device.SamplerCreate(i));
        _placeholder = SplatShaders.Device.CreateTexture(new RDTextureFormat { Format = Device.DataFormat.R8G8B8A8Unorm, Width = 1, Height = 1, UsageBits = Device.TextureUsageBits.SamplingBit },
            [new byte[4]]);
    }

    /// <summary>
    /// Only for closing. Godot crashes if it has to free textures itself that UniformSetCacheRD has something for
    /// </summary>
    public static void Free()
    {
        Current.Clear();
        SplatCameras.SetEnabled(false);
        _buffers?.Free();
        _buffers = null;
        if (!_sampler.IsValid) return;
        SplatShaders.Device.FreeRid(_placeholder);
        SplatShaders.Device.FreeRid(_sampler);
        _placeholder = _sampler = new Rid();
    }

    private static readonly StringName Context = "gaussian_splats", TextureName = "color";
    private static readonly Dictionary<long, Rid> DrawPipelines = new(), CompositePipelines = new();

    /// <summary>
    /// Draws everything one camera sees
    /// </summary>
    public static void Draw(RenderData renderData, uint cullMask)
    {
        //if the garbage collector is the last one to let go of it, godot frees its textures on the wrong thread and crashes
        using var target = renderData.GetRenderSceneBuffers() as RenderSceneBuffersRD;
        if (target is null) return;
        var scene = renderData.GetRenderSceneData();
        var size = target.GetInternalSize();
        if (size.X <= 0 || size.Y <= 0) return;
        var camera = scene.GetCamTransform();
        var drawn = _buffers is null ? [] : Current.Where(i => (i.LayerMask & cullMask) != 0 && i.Transform.IsFinite() && i.Transform.Basis.Determinant() != 0f)
            .OrderBy(i => -(i.Transform.Origin - camera.Origin).Dot(camera.Basis.Z)).ToArray();

        var device = SplatShaders.Device;
        var views = target.GetViewCount();
        var multisampled = target.GetMsaa3D() is not RenderingServer.ViewportMsaa.Disabled;
        if (drawn.Length > 0) target.CreateTexture(Context, TextureName, Format, (uint)(Device.TextureUsageBits.ColorAttachmentBit | Device.TextureUsageBits.SamplingBit),
            Device.TextureSamples.Samples1, size, views, 1, true, false);
        for (var view = 0u; view < views; view++)
        {
            var texture = _placeholder; //transparent, for cameras without splats that only have to remove the marks
            if (drawn.Length > 0)
            {
                texture = target.GetTextureSlice(Context, TextureName, view, 0, 1, 1);
                var framebuffer = SafeCalls.GetFramebuffer(texture, target.GetDepthLayer(view));
                var projection = scene.GetViewProjection(view); //already converted for vulkan and godot's depth
                var first = true;
                foreach (var splats in drawn)
                {
                    DrawOne(splats, camera, projection, size, framebuffer, first);
                    first = false;
                }
            }

            var result = SafeCalls.GetFramebuffer(target.GetColorLayer(view, multisampled), target.GetDepthLayer(view, multisampled));
            var list = device.DrawListBegin(result, Device.DrawFlags.DefaultAll);
            device.DrawListBindRenderPipeline(list, GetPipeline(CompositePipelines, result, CompositeShader.Value, false));
            device.DrawListBindUniformSet(list, SafeCalls.GetUniformSet(CompositeShader.Value, 0, SplatShaders.Uniform(0, _sampler, texture)), 0);
            device.DrawListDraw(list, false, 1, 3);
            device.DrawListEnd();
        }
    }

    private static void DrawOne(Drawn splats, Transform3D camera, Projection projection, Vector2I size, Rid framebuffer, bool clear)
    {
        var device = SplatShaders.Device;
        var data = splats.Data;
        //the data is still in unity's coordinates
        var transform = splats.Transform * Transform3D.FlipX;
        Span<Parameters> parameters =
        [
            new Parameters
            {
                ViewFromObject = new Projection(camera.AffineInverse() * transform),
                ClipFromView = projection,
                CameraPosition = transform.AffineInverse() * camera.Origin,
                SplatCount = (uint)data.SplatCount,
                ScreenSize = size,
                SizeScale = splats.SizeScale,
                OpacityScale = splats.OpacityScale,
                PositionFormat = data.PositionFormat,
                RotationFormat = data.RotationFormat,
                ScaleFormat = data.ScaleFormat,
                ColorFormat = data.ColorFormat,
                HarmonicsFormat = data.HarmonicsFormat,
                HarmonicsIndexes = data.HarmonicsIndexes,
                ChunkCount = data.ChunkCount,
                HarmonicsOrder = splats.HarmonicsOrder,
                HarmonicsOnly = splats.HarmonicsOnly ? 1 : 0,
                ColorStride = data.ColorStride,
            },
        ];
        var bytes = MemoryMarshal.AsBytes(parameters);
        device.BufferUpdate(_buffers.Parameters, 0, (uint)bytes.Length, bytes);
        device.BufferUpdate(_buffers.Arguments, 0, 16, MemoryMarshal.AsBytes<uint>([0, 1, 0, 0]));

        var compute = device.ComputeListBegin();
        device.ComputeListBindComputePipeline(compute, ViewShader.Value.pipeline);
        device.ComputeListBindUniformSet(compute, data.GetUniformSet(ViewShader.Value.shader, _sampler, _placeholder), 0);
        device.ComputeListBindUniformSet(compute, _buffers.ViewSet, 1);
        device.ComputeListDispatch(compute, SplatShaders.Groups(data.SplatCount, 256), 1, 1);
        device.ComputeListAddBarrier(compute);
        _buffers.Sorter.Sort(compute, data.SplatCount);
        device.ComputeListEnd();

        var list = device.DrawListBegin(framebuffer, clear ? Device.DrawFlags.ClearColor0 : Device.DrawFlags.DefaultAll, clear ? [new Color(0, 0, 0, 0)] : []);
        device.DrawListBindRenderPipeline(list, GetPipeline(DrawPipelines, framebuffer, DrawShader.Value, true));
        device.DrawListBindUniformSet(list, _buffers.DrawSet, 0);
        device.DrawListDrawIndirect(list, false, _buffers.Arguments, 0, 1, 16);
        device.DrawListEnd();
    }

    /// <param name="underneath">Blends behind what's already there and tests the depth, otherwise on top of everything without a
    /// mark, and removes the marks</param>
    private static Rid GetPipeline(Dictionary<long, Rid> pipelines, Rid framebuffer, Rid shader, bool underneath)
    {
        var device = SplatShaders.Device;
        var format = device.FramebufferGetFormat(framebuffer);
        if (pipelines.TryGetValue(format, out var pipeline)) return pipeline;
        var source = underneath ? Device.BlendFactor.OneMinusDstAlpha : Device.BlendFactor.SrcAlpha;
        var destination = underneath ? Device.BlendFactor.One : Device.BlendFactor.OneMinusSrcAlpha;
        var blend = new RDPipelineColorBlendState
        {
            Attachments =
            [
                new RDPipelineColorBlendStateAttachment
                {
                    EnableBlend = true, SrcColorBlendFactor = source, DstColorBlendFactor = destination, SrcAlphaBlendFactor = source, DstAlphaBlendFactor = destination,
                },
            ],
        };
        //godot's depth is 1 at the near plane
        var depth = new RDPipelineDepthStencilState { EnableDepthTest = underneath, EnableDepthWrite = false, DepthCompareOperator = Device.CompareOperator.GreaterOrEqual };
        if (!underneath)
        {
            depth.EnableStencil = true;
            depth.FrontOpCompare = depth.BackOpCompare = Device.CompareOperator.NotEqual;
            depth.FrontOpReference = depth.BackOpReference = SplatMarks.Value;
            depth.FrontOpCompareMask = depth.BackOpCompareMask = depth.FrontOpWriteMask = depth.BackOpWriteMask = 255;
            depth.FrontOpPass = depth.BackOpPass = depth.FrontOpDepthFail = depth.BackOpDepthFail = Device.StencilOperation.Keep;
            depth.FrontOpFail = depth.BackOpFail = Device.StencilOperation.Zero;
        }
        var samples = new RDPipelineMultisampleState { SampleCount = device.FramebufferFormatGetTextureSamples(format) };
        return pipelines[format] = device.CreateRenderPipeline(shader, format, samples, depth, blend);
    }
}
