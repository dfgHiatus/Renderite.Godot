using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Godot;
using Renderite.Godot.Source.Cameras;
using Renderite.Godot.Source.Splats;

namespace Renderite.Godot.Source;

/// <summary>
/// Saves what the motion blur of the window got and made in one frame, for tools/qa.py
/// </summary>
public static class QaMotionBlur
{
    public static readonly StringName Context = "motion_blur_qa";
    public static readonly StringName[] Names = ["result", "camera", "objects", "input"];
    /// <summary>
    /// Set while a frame should be kept. Then holds the textures of Names, and the size
    /// </summary>
    public static Rid[] Textures;
    public static bool Wanted;
    public static Vector2I Size;

    /// <summary>
    /// Writes name.input.raw, name.result.raw (colors), name.camera.raw and name.objects.raw (movement in pixels, and distance), all with
    /// four half floats per pixel, from top to bottom
    /// </summary>
    public static async Task<string> Capture(Node node, string folder, string name)
    {
        Textures = null;
        Wanted = true;
        for (var i = 0; i < 10 && Textures is null; i++) await node.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        Wanted = false;
        if (Textures is null) throw new InvalidOperationException("nothing was blurred");
        for (var i = 0; i < Names.Length; i++)
            File.WriteAllBytes(Path.Combine(folder, $"{name}.{Names[i]}.raw"), SplatShaders.Device.TextureGetData(Textures[i], 0));
        return $"{Size.X} {Size.Y}";
    }
}
