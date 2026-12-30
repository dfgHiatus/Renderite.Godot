using System.Collections.Generic;
using System.Linq;
using Godot;
using Renderite.Godot.Source.Cameras;
using Renderite.Godot.Source.Splats;
using Renderite.Shared;

namespace Renderite.Godot.Source.Scene;

/// <summary>
/// Which kind of view each camera is (the user's own view, a mirror, a photo...). Something can look different for one kind, or be hidden
/// from a single camera. Godot can only do that with layer masks. As long as every camera that sees a layer agrees, objects stay
/// on it. Otherwise each group of equal cameras gets a bit of its own, and the object is only on the bits of the ones that see it
/// </summary>
public static class ViewContexts
{
    public static uint Bit(RenderingContext context) => 1u << (int)context;
    /// <summary>
    /// Cameras without a context, such as reflection probes. They never see overrides
    /// </summary>
    private const uint NoContext = 1u << 31;
    public const uint All = uint.MaxValue;

    /// <summary>
    /// Cameras that see the same
    /// </summary>
    /// <param name="Context">See Bit</param>
    /// <param name="Mask">The layers they draw</param>
    /// <param name="Exclusion">See Set</param>
    private sealed record View(uint Context, uint Mask, uint Exclusion);
    private static readonly Dictionary<Rid, View> Cameras = new();
    private static readonly Dictionary<Rid, uint> CullMasks = new();
    private static readonly Dictionary<Rid, uint> LodMasks = new();
    private static readonly HashSet<Rid> Active = [];
    private static readonly Dictionary<View, uint> Bits = new();
    private static View[] _views = [];
    private static bool _changed;
    private static bool _outOfMasksWarned;

    /// <summary>
    /// The contexts that something is drawn for in this frame
    /// </summary>
    public static uint ActiveContexts { get; private set; }
    /// <summary>
    /// The context of the window: UserView, or ExternalView if the user looks through a camera or sees themselves from outside
    /// </summary>
    public static RenderingContext Main { get; private set; }

    /// <summary>
    /// Has to be called for every camera, and again when something changed. Also sets its cull mask
    /// </summary>
    /// <param name="mask">The layers it draws</param>
    /// <param name="active">Whether it draws in this frame</param>
    /// <param name="exclusion">A bit only this camera has, if some nodes are hidden from it (TransformNode.ExcludeFrom)</param>
    public static void Set(Rid camera, RenderingContext? context, uint mask, bool active, uint exclusion = 0)
    {
        var view = new View(context is { } c ? Bit(c) : NoContext, mask, exclusion);
        if (!Cameras.TryGetValue(camera, out var old) || old != view)
        {
            Cameras[camera] = view;
            _changed |= active;
            UpdateCullMask(camera, view);
        }
        if (active ? Active.Add(camera) : Active.Remove(camera)) _changed = true;
    }
    private static Rid _mainCamera;
    public static void SetMain(Rid camera, bool isExternal, uint mask)
    {
        if (_mainCamera != camera && Active.Remove(_mainCamera)) _changed = true;
        _mainCamera = camera;
        Main = isExternal ? RenderingContext.ExternalView : RenderingContext.UserView;
        Set(camera, Main, mask, true);
    }
    public static void Remove(Rid camera)
    {
        Cameras.Remove(camera);
        CullMasks.Remove(camera);
        SplatCameras.Remove(camera);
        AmbientOcclusion.Remove(camera);
        CameraEffects.Remove(camera);
        if (Active.Remove(camera)) _changed = true;
    }
    private static void UpdateCullMask(Rid camera, View view)
    {
        var mask = view.Mask | Bits.GetValueOrDefault(view);
        SplatCameras.SetCullMask(camera, mask);
        mask |= LodMasks.GetValueOrDefault(camera);
        if (CullMasks.TryGetValue(camera, out var old) && old == mask) return;
        CullMasks[camera] = mask;
        RenderingServer.CameraSetCullMask(camera, mask);
    }

    /// <summary>
    /// A bit for LOD levels, see ILodCamera.LodMask. Stays until it's set to 0
    /// </summary>
    public static void SetLodMask(Rid camera, uint mask)
    {
        if (mask == 0) LodMasks.Remove(camera);
        else LodMasks[camera] = mask;
        if (Cameras.TryGetValue(camera, out var view)) UpdateCullMask(camera, view);
    }
    /// <summary>
    /// The layers a camera draws, without the bit for LOD levels
    /// </summary>
    public static uint GetCullMask(Rid camera) => Cameras.TryGetValue(camera, out var view) ? view.Mask | Bits.GetValueOrDefault(view) : 0;

    private static readonly HashSet<TransformNode> Excluded = [];
    public static void SetHasExclusions(TransformNode node, bool excluded)
    {
        if (excluded) Excluded.Add(node);
        else Excluded.Remove(node);
    }

    /// <summary>
    /// Call this after all cameras of this frame are set. Returns whether results of Restrict from before are outdated
    /// </summary>
    public static bool Update()
    {
        if (!_changed) return false;
        _changed = false;
        var views = Active.Select(i => Cameras[i]).Distinct().ToArray();
        ActiveContexts = views.Aggregate(0u, (sum, i) => sum | i.Context);
        if (views.Length == _views.Length && views.All(_views.Contains)) return false;
        _views = views;
        foreach (var view in Bits.Keys.Where(i => !views.Contains(i)).ToArray())
        {
            CameraInstance.ReturnMask(Bits[view]);
            Bits.Remove(view);
            foreach (var (camera, used) in Cameras)
                if (used == view) UpdateCullMask(camera, view);
        }
        Excluded.RemoveWhere(i => !GodotObject.IsInstanceValid(i));
        foreach (var node in Excluded) node.UpdateLayer(true);
        return true;
    }

    /// <summary>
    /// The layer mask for something that only some cameras see
    /// </summary>
    /// <param name="mask">Its normal mask</param>
    /// <param name="contexts">The contexts that see it</param>
    /// <param name="exclusions">The bits of the cameras that don't</param>
    public static uint Restrict(uint mask, uint contexts, uint exclusions = 0)
    {
        if (contexts == 0) return 0;
        uint result = 0;
        for (var rest = mask; rest != 0; rest &= rest - 1)
        {
            var layer = rest & (~rest + 1);
            bool any = false, all = true;
            foreach (var view in _views)
            {
                if (((view.Mask | Bits.GetValueOrDefault(view)) & layer) == 0) continue;
                var sees = Sees(view);
                any |= sees;
                all &= sees;
            }
            if (all) //or nobody draws this layer
            {
                result |= layer;
                continue;
            }
            if (!any) continue;
            foreach (var view in _views)
                if (((view.Mask | Bits.GetValueOrDefault(view)) & layer) != 0 && Sees(view)) result |= GetBit(view);
        }
        return result;

        bool Sees(View view) => (view.Context & contexts) != 0 && (view.Exclusion & exclusions) == 0;
    }
    private static uint GetBit(View view)
    {
        if (Bits.TryGetValue(view, out var bit)) return bit;
        bit = CameraInstance.TakeMask();
        if (bit == 0)
        {
            if (!_outOfMasksWarned) GD.PushWarning("Too many different cameras, some objects are missing in a few of them");
            _outOfMasksWarned = true;
            return 0;
        }
        Bits[view] = bit;
        foreach (var (camera, used) in Cameras)
            if (used == view) UpdateCullMask(camera, view);
        return bit;
    }
}
