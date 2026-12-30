using System.Collections.Generic;
using System.Linq;
using Godot;
using Renderite.Godot.Source.Scene;
using Renderite.Shared;
using Environment = Godot.Environment;

namespace Renderite.Godot.Source.Cameras;

/// <summary>
/// The effects unity adds to cameras with post processing: bloom here, antialiasing on the viewport, and AmbientOcclusion, ScreenReflections and MotionBlur
/// </summary>
public static class PostProcessing
{
    /// <summary>
    /// Unity adds up blurs that get twice as wide each time, how many depends on the size of the picture. These are the levels of godot's
    /// glow that look like it, for pictures of different widths. They were calculated from the shaders and settings in unity's renderer
    /// (diffusion 6). Godot only calculates levels above 0.01 but adds all above 0.0001, so there must be none between
    /// </summary>
    private static readonly (int size, float[] levels)[] BloomLevels =
    [
        (256, [2.87f, 0.11f]),
        (384, [2.19f, 0.79f]),
        (512, [2.78f, 0.93f, 0.27f]),
        (640, [2.48f, 0.93f, 0.58f]),
        (800, [2.23f, 0.68f, 1.09f]),
        (1024, [3.14f, 0f, 1.66f, 0.19f]),
        (1280, [2.83f, 0.09f, 1.58f, 0.50f]),
        (1600, [2.28f, 0.58f, 1.11f, 1.03f]),
        (1920, [1.93f, 0.86f, 0.81f, 1.35f, 0.05f]),
        (2560, [2.72f, 0.48f, 0.96f, 1.29f, 0.55f]),
        (3440, [2.20f, 0.52f, 1.25f, 0.84f, 1.19f]),
        (3840, [2.04f, 0.52f, 1.35f, 0.67f, 1.37f, 0.06f]),
        (5120, [2.83f, 0.12f, 1.55f, 0.53f, 1.45f, 0.53f]),
        (7680, [1.99f, 0.69f, 1.02f, 1.16f, 0.73f, 1.34f, 0.06f]),
    ];
    private const int GodotLevels = 7;
    /// <summary>
    /// Brighter colors add more: unity adds color² * 0.15 for normal ones, and color - 1.6 for those above 3.3 (threshold 1.25, soft knee 1).
    /// Godot's curve can't do that exactly, this is close up to emission colors of about 3
    /// </summary>
    private const float BloomThreshold = -0.625f, BloomScale = 6f, BloomGain = 0.87f;
    /// <summary>
    /// Unity's limit of 6 for colors that are added, but linear
    /// </summary>
    private const float BloomLimit = 51.5f;
    /// <summary>
    /// The bloom intensity in the settings, for cameras
    /// </summary>
    private const float DefaultIntensity = 1f;
    private static readonly Dictionary<int, Environment> Skies = new();

    /// <summary>
    /// The environment for a camera that draws the sky. The others change their own with SetBloom
    /// </summary>
    public static Rid GetSky(Vector2I size)
    {
        var levels = GetLevels(size);
        if (Skies.TryGetValue(levels, out var environment)) return environment.GetRid();
        environment = CameraInstance.CreateEnvironment();
        environment.BackgroundMode = Environment.BGMode.Sky;
        SetBloom(environment, size);
        Skies[levels] = environment;
        return environment.GetRid();
    }

    private static int GetLevels(Vector2I size)
    {
        float Distance((int size, float[]) levels) => Mathf.Abs(Mathf.Log((float)Mathf.Max(1, Mathf.Max(size.X, size.Y)) / levels.size));
        return System.Array.IndexOf(BloomLevels, BloomLevels.MinBy(Distance));
    }
    public static void SetBloom(Environment environment, Vector2I size, float intensity = DefaultIntensity)
    {
        var levels = BloomLevels[GetLevels(size)].levels;
        environment.GlowEnabled = true;
        environment.GlowNormalized = false;
        environment.GlowIntensity = GetStrength(intensity) * BloomGain;
        environment.GlowStrength = 1f;
        environment.GlowBloom = 0f;
        environment.GlowHdrThreshold = BloomThreshold;
        environment.GlowHdrScale = BloomScale;
        environment.GlowHdrLuminanceCap = BloomLimit;
        environment.GlowBlendMode = Environment.GlowBlendModeEnum.Additive;
        for (var i = 0; i < GodotLevels; i++) environment.SetGlowLevel(i, i < levels.Length ? levels[i] : 0f);
    }
    private static float GetStrength(float intensity) => Mathf.Pow(2f, intensity / 10f) - 1f;

    //the main view, with the user's settings
    private static volatile PostProcessingConfig _new;
    private static PostProcessingConfig _config;
    private static Environment _environment;
    private static (Vector2I size, float bloom, AntiAliasingMethod antialiasing)? _applied;

    /// <summary>
    /// Can be called on any thread
    /// </summary>
    public static void Handle(PostProcessingConfig config) => _new = new PostProcessingConfig
    {
        bloomIntensity = config.bloomIntensity, ambientOcclusionIntensity = config.ambientOcclusionIntensity, motionBlurIntensity = config.motionBlurIntensity, antialiasing = config.antialiasing,
        screenSpaceReflections = config.screenSpaceReflections,
    };

    /// <summary>
    /// Call this once per frame, on the main thread
    /// </summary>
    /// <param name="vrActive">Nothing is added in VR</param>
    //TODO: VR
    public static void UpdateMain(Camera3D camera, ICollection<RenderSpace> spaces, bool vrActive)
    {
        if (_new is { } config)
        {
            _new = null;
            _config = config;
        }
        if (_config is null) return;
        var output = HeadOutputManager.Instance;
        //unlike bloom also in VR and behind the dash, like in unity. it's before everything transparent, so it doesn't change the dash
        AmbientOcclusion.Set(output.ActiveCamera.GetCameraRid(), AmbientOcclusion.TestIntensity ?? _config.ambientOcclusionIntensity, true);
        //unity's renderer turns the reflections off for SMAA in VR. not for the dash, they don't change it
        var hasReflections = ScreenReflections.TestEnabled ?? _config.screenSpaceReflections;
        ScreenReflections.Set(output.Camera.GetCameraRid(), !vrActive && hasReflections);
        if (vrActive) ScreenReflections.Set(output.ActiveCamera.GetCameraRid(), hasReflections && _config.antialiasing is not AntiAliasingMethod.SMAA);
        //unity draws the dash with another camera without effects. here they would make its text blurry
        var isOff = vrActive || spaces.Any(i => i.IsActive && i.Meshes.Any(IsOverlay));
        MotionBlur.SetMain(camera, isOff ? 0f : _config.motionBlurIntensity, spaces.FirstOrDefault(i => i.IsActive && !i.IsOverlay)?.Id ?? 0);
        var size = (Vector2I)camera.GetViewport().GetVisibleRect().Size;
        var state = (size, isOff ? 0f : _config.bloomIntensity, isOff ? AntiAliasingMethod.Off : _config.antialiasing);
        if (_applied == state) return;
        _applied = state;

        if (state.Item2 > 0f)
        {
            if (_environment is null)
            {
                _environment = CameraInstance.CreateEnvironment();
                _environment.BackgroundMode = Environment.BGMode.Sky;
            }
            SetBloom(_environment, size, state.Item2);
            camera.Environment = _environment;
        }
        else camera.Environment = null;
        RenderingServer.ViewportSetScreenSpaceAA(camera.GetViewport().GetViewportRid(), state.Item3 switch
        {
            AntiAliasingMethod.Off => RenderingServer.ViewportScreenSpaceAA.Disabled,
            AntiAliasingMethod.FXAA => RenderingServer.ViewportScreenSpaceAA.Fxaa,
            _ => RenderingServer.ViewportScreenSpaceAA.Smaa, //TAA needs motion vectors, which not all shaders have here
        });
    }
    private static bool IsOverlay(MeshInstance mesh) =>
        mesh.InstanceValid && (mesh.Base.LayerMask & TransformNode.OverlayMask) != 0 && mesh.Materials.Any(i => i is not null) && mesh.Base.IsVisibleInTree();
}
