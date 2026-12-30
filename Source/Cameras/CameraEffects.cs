using System.Collections.Generic;
using System.Linq;
using Godot;
using Godot.Collections;
using Renderite.Godot.Source.Helpers;

namespace Renderite.Godot.Source.Cameras;

/// <summary>
/// The order of the effects of one camera, if they're called at the same time (CompositorEffect.EffectCallbackType)
/// </summary>
public enum CameraEffect
{
    Reflections,
    AmbientOcclusion,
    MotionBlurVelocity,
    Splats,
    MotionBlur,
}

/// <summary>
/// Puts the compositor effects of different features together, because a camera can only have one compositor. A camera's own compositor also
/// replaces the one of the scenario, so what's set for all cameras is added to it. Only use this on the main thread
/// </summary>
public static class CameraEffects
{
    private sealed class Slots
    {
        public readonly SortedDictionary<CameraEffect, CompositorEffect> Effects = new();
        public Rid Compositor;
    }
    private static readonly Slots All = new();
    private static readonly System.Collections.Generic.Dictionary<Rid, Slots> Cameras = new();

    /// <summary>
    /// For all cameras that have no own effect of this kind
    /// </summary>
    /// <param name="effect">Null removes it</param>
    public static void SetForAll(CameraEffect kind, CompositorEffect effect)
    {
        if (!Set(All, kind, effect)) return;
        Apply(All, All.Effects.Values);
        RenderingServer.ScenarioSetCompositor(Main.Scenario, All.Compositor);
        foreach (var camera in Cameras.Values) Apply(camera);
    }

    /// <param name="effect">Null removes it. This doesn't free it</param>
    public static void Set(Rid camera, CameraEffect kind, CompositorEffect effect)
    {
        if (!Cameras.TryGetValue(camera, out var slots))
        {
            if (effect is null) return;
            Cameras[camera] = slots = new Slots();
        }
        if (!Set(slots, kind, effect)) return;
        if (slots.Effects.Count == 0)
        {
            Remove(camera);
            return;
        }
        var isNew = !slots.Compositor.IsValid;
        Apply(slots);
        if (isNew) RenderingServer.CameraSetCompositor(camera, slots.Compositor);
    }

    /// <summary>
    /// Call this before the camera is freed
    /// </summary>
    public static void Remove(Rid camera)
    {
        if (!Cameras.Remove(camera, out var slots)) return;
        RenderingServer.CameraSetCompositor(camera, new Rid());
        RenderingServer.FreeRid(slots.Compositor);
    }

    /// <summary>
    /// Only for closing
    /// </summary>
    public static void Free()
    {
        foreach (var camera in Cameras.Keys.ToArray()) Remove(camera);
        All.Effects.Clear();
        if (!All.Compositor.IsValid) return;
        RenderingServer.ScenarioSetCompositor(Main.Scenario, new Rid());
        RenderingServer.FreeRid(All.Compositor);
        All.Compositor = new Rid();
    }

    private static bool Set(Slots slots, CameraEffect kind, CompositorEffect effect)
    {
        if (slots.Effects.GetValueOrDefault(kind) == effect) return false;
        if (effect is null) slots.Effects.Remove(kind);
        else slots.Effects[kind] = effect;
        return true;
    }
    private static void Apply(Slots slots) =>
        Apply(slots, All.Effects.Where(i => !slots.Effects.ContainsKey(i.Key)).Concat(slots.Effects).OrderBy(i => i.Key).Select(i => i.Value));
    private static void Apply(Slots slots, IEnumerable<CompositorEffect> effects)
    {
        if (!slots.Compositor.IsValid) slots.Compositor = RenderingServer.CompositorCreate();
        var ids = new Array<Rid>(effects.Select(i => i.GetRid()));
        SafeCalls.Call(ids, i =>
        {
            RenderingServer.CompositorSetCompositorEffects(slots.Compositor, i);
            return true;
        });
    }
}
