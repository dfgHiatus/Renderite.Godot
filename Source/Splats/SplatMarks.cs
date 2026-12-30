using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Renderite.Godot.Source.Cameras;

namespace Renderite.Godot.Source.Splats;

/// <summary>
/// Unity puts splats onto the picture before everything with a render queue above 2500. If that's opaque (Unlit is 2550 by default)
/// it covers all splats, even ones in front of it. Godot draws everything opaque at once, so instead these materials mark their pixels
/// in the stencil buffer. SplatDrawing leaves out the marked ones and removes the marks, before UI uses the stencil. Only the surface
/// that's visible in the end writes the stencil, because godot draws the depth first.
/// The materials need another shader for that, so they only have it while there are splats, or an effect that unity also draws before
/// those materials (NeededForEffects). Such effects can read the marks at PostSky, SplatDrawing removes them afterwards
/// </summary>
public static class SplatMarks
{
    /// <summary>
    /// Not used by UI masks, see MaterialInstance.ConvertNestedMask
    /// </summary>
    public const int Value = 200;

    private static readonly ConcurrentDictionary<MaterialInstance, bool> Late = new();
    private static volatile bool _enabled;
    private static Task _task = Task.CompletedTask;

    public static bool Enabled => _enabled || EnabledForTests;
    /// <summary>
    /// For QaOcclusion, which has no materials of the game
    /// </summary>
    public static bool EnabledForTests;
    private static readonly HashSet<CameraEffect> Needing = [];
    public static bool NeededForEffects => Needing.Count > 0;
    /// <summary>
    /// Call this if an effect other than splats needs the marks, or not anymore. Main thread only
    /// </summary>
    public static void SetNeeded(CameraEffect effect, bool needed)
    {
        if (needed) Needing.Add(effect);
        else Needing.Remove(effect);
    }

    /// <summary>
    /// Call this for materials with a queue above 2500, before MaterialInstance.UpdateSplatMark
    /// </summary>
    public static void Register(MaterialInstance material) => Late[material] = true;

    /// <summary>
    /// Changes the materials on another thread, because that can take a while. Main thread only
    /// </summary>
    /// <returns>Whether all of them are changed</returns>
    public static bool Set(bool enabled)
    {
        if (!_task.IsCompleted) return false;
        if (_enabled == enabled) return true;
        _enabled = enabled;
        _task = RendererManager.Instance.RunInBackground(() =>
        {
            foreach (var material in Late.Keys) material.UpdateSplatMark();
        });
        return false;
    }
}
