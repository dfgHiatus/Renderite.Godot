using System.Collections.Generic;
using Godot;
using Renderite.Godot.Source.Cameras;

namespace Renderite.Godot.Source.Splats;

/// <summary>
/// Adds the splats to the cameras. Godot doesn't tell compositor effects what a camera's cull mask is, so cameras that don't just
/// draw the default layer have an effect of their own. All others use the scenario's, without knowing about splats
/// </summary>
public static class SplatCameras
{
    private static readonly Dictionary<Rid, uint> Masks = new();
    private static readonly Dictionary<Rid, SplatEffect> Effects = new();
    private static SplatEffect _default;
    private static bool _enabled;
    public static bool Enabled => _enabled;

    /// <summary>
    /// ViewContexts calls this for every change of a cull mask
    /// </summary>
    public static void SetCullMask(Rid camera, uint mask)
    {
        if (mask == TransformNode.DefaultMask && !Masks.ContainsKey(camera)) return;
        if (Masks.TryGetValue(camera, out var old) && old == mask) return;
        Masks[camera] = mask;
        if (_enabled) Apply(camera, mask);
    }
    public static void Remove(Rid camera)
    {
        Masks.Remove(camera);
        if (!Effects.Remove(camera, out var effect)) return;
        CameraEffects.Set(camera, CameraEffect.Splats, null);
        effect.Dispose();
    }
    private static void Apply(Rid camera, uint mask)
    {
        if (!Effects.TryGetValue(camera, out var effect))
        {
            Effects[camera] = effect = new SplatEffect();
            CameraEffects.Set(camera, CameraEffect.Splats, effect);
        }
        effect.CullMask = mask;
        effect.Enabled = true;
    }

    /// <summary>
    /// Without splats godot skips the effects completely
    /// </summary>
    public static void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        if (enabled)
        {
            if (_default is null)
            {
                _default = new SplatEffect { CullMask = TransformNode.DefaultMask };
                CameraEffects.SetForAll(CameraEffect.Splats, _default);
            }
            foreach (var (camera, mask) in Masks) Apply(camera, mask);
        }
        if (_default is not null) _default.Enabled = enabled;
        foreach (var effect in Effects.Values) effect.Enabled = enabled;
    }
}

public partial class SplatEffect : CompositorEffect
{
    public uint CullMask;

    public SplatEffect()
    {
        EffectCallbackType = EffectCallbackTypeEnum.PreTransparent;
        AccessResolvedDepth = true; //the splats are drawn without multisampling
    }

    public override void _RenderCallback(int effectCallbackType, RenderData renderData) => SplatDrawing.Draw(renderData, CullMask);
}
