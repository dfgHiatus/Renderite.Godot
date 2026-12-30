using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Godot;
using Renderite.Godot.Source.Splats;

namespace Renderite.Godot.Source;

/// <summary>
/// Saves what the motion blur of the window got and made in one frame, for tools/qa.py
/// </summary>
public static class QaMotionBlur
{
    private static readonly StringName Context = "motion_blur_qa";
    public static readonly StringName InputName = "input", ResultName = "result", CameraName = "camera", ObjectsName = "objects";
    private static readonly Dictionary<StringName, Rid> Textures = new();
    private static bool _wanted;
    private static Vector2I _size;
    public static Vector2 DepthRow;

    public static bool IsWanted(RenderSceneBuffersRD target) =>
        _wanted && target.GetRenderTarget() == RenderingServer.ViewportGetRenderTarget(Main.Instance.GetViewport().GetViewportRid());

    /// <summary>
    /// A texture for the frame that's captured
    /// </summary>
    public static Rid Keep(RenderSceneBuffersRD target, StringName name, Vector2I size)
    {
        _size = size;
        return Textures[name] = target.CreateTexture(Context, name, RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            (uint)(RenderingDevice.TextureUsageBits.StorageBit | RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanCopyFromBit),
            RenderingDevice.TextureSamples.Samples1, size, 1, 1, true, false);
    }

    /// <summary>
    /// Writes name.input.raw, name.result.raw (colors), name.camera.raw and name.objects.raw (movement in pixels to each side, and distance;
    /// only from the camera's movement, and what was used), all with four half floats per pixel, from top to bottom
    /// </summary>
    public static async Task<string> Capture(Node node, string folder, string name)
    {
        Textures.Clear();
        _wanted = true;
        for (var i = 0; i < 10 && Textures.Count < 4; i++) await node.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        _wanted = false;
        if (Textures.Count < 4) throw new InvalidOperationException("nothing was blurred");
        foreach (var (kind, texture) in Textures)
            File.WriteAllBytes(Path.Combine(folder, $"{name}.{kind}.raw"), SplatShaders.Device.TextureGetData(texture, 0));
        return $"{_size.X} {_size.Y} near {DepthRow.Y / (1f + DepthRow.X)} far {DepthRow.Y / DepthRow.X}";
    }
}
