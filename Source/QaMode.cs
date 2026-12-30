using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Renderite.Godot.Source.Cameras;
using Renderite.Godot.Source.Scene;
using Renderite.Shared;
using File = System.IO.File;
using Key = Godot.Key;
using Path = System.IO.Path;

namespace Renderite.Godot.Source;

/// <summary>
/// Lets tools/qa.py drive the renderer. Only exists when started with "--qa folder". Reads one command at a time from in.txt in
/// that folder and answers in out.txt. Real mouse and keyboard input is ignored while it's active, and the cursor is left alone
/// </summary>
public partial class QaMode : Node
{
    public const string Argument = "--qa";
    /// <summary>
    /// Device id of the events sent by this class, to tell them apart from real input
    /// </summary>
    public const int Device = 77;

    public static bool Enabled { get; private set; }
    public static Vector2 MousePosition { get; private set; }
    public static MouseButton HeldButton { get; private set; }

    /// <summary>
    /// Number of shader and texture uploads, which stops growing when loading is done. Counted off the main thread
    /// </summary>
    private static int _uploads;
    public static void CountUpload() => Interlocked.Increment(ref _uploads);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly string _folder;
    private bool _busy;

    public QaMode()
    {
    }
    public QaMode(string folder)
    {
        _folder = folder;
        Enabled = true;
    }

    public override void _Ready()
    {
        base._Ready();
        MousePosition = (Vector2)GetWindow().Size / 2;
        GD.Print($"QA mode, commands are read from {_folder}");
    }

    public override void _Process(double delta)
    {
        base._Process(delta);
        var path = Path.Combine(_folder, "in.txt");
        if (_busy || !File.Exists(path)) return;
        string command;
        try
        {
            command = File.ReadAllText(path).Trim();
            File.Delete(path);
        }
        catch (System.IO.IOException)
        {
            return; //still being moved into place, try again next frame
        }
        _busy = true;
        _ = Run(command);
    }

    private async Task Run(string command)
    {
        string answer;
        try
        {
            answer = "ok " + await Execute(command.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
        catch (Exception ex)
        {
            answer = "error " + ex.Message;
            GD.PrintErr($"QA command '{command}' failed: {ex}");
        }
        //moved into place, so it's never read half written
        var temporary = Path.Combine(_folder, "out.tmp");
        File.WriteAllText(temporary, answer);
        File.Move(temporary, Path.Combine(_folder, "out.txt"), true);
        _busy = false;
    }

    private async Task<string> Execute(string[] command)
    {
        switch (command[0])
        {
            case "status":
                return $"{RendererManager.Instance.LastFrameIndex} {_uploads}";
            case "speed":
                return await MeasureSpeed();
            case "occlusion": //occlusion 0.5 replaces the user's setting, without changing it
                AmbientOcclusion.TestIntensity = command[1].ToFloat();
                await WaitForHost();
                return "";
            case "reflections": //reflections true replaces the user's setting, without changing it
                ScreenReflections.TestEnabled = bool.Parse(command[1]);
                await WaitForHost();
                return "";
            case "key":
                await PressKeys(command[1].Split('+').Select(i => Enum.Parse<Key>(i, true)).ToArray());
                return "";
            case "mouse":
                MousePosition = new Vector2(command[1].ToFloat(), command[2].ToFloat());
                return "";
            case "click":
                HeldButton = Enum.Parse<MouseButton>(command.ElementAtOrDefault(1) ?? "Left", true);
                await WaitForHost();
                HeldButton = MouseButton.None;
                return "";
            case "look":
                Input.ParseInputEvent(new InputEventMouseMotion { Device = Device, Relative = new Vector2(command[1].ToFloat(), command[2].ToFloat()) });
                return "";
            case "pan": //pan 12 0 20 name motion, looks around by that much in every frame, and saves the last ones, and what the motion blur does
                var step = new Vector2(command[1].ToFloat(), command[2].ToFloat());
                var panning = true;
                _ = Pan();
                for (var i = 0; i < command[3].ToInt(); i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                try
                {
                    if (command.ElementAtOrDefault(5) == "motion") await QaMotionBlur.Capture(this, _folder, command[4]);
                    await Capture(command[4], 3);
                }
                finally
                {
                    panning = false;
                }
                return "";
                async Task Pan()
                {
                    while (panning)
                    {
                        Input.ParseInputEvent(new InputEventMouseMotion { Device = Device, Relative = step });
                        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    }
                }
            case "effects": //effects 0.5 1, the intensity of motion blur (camera: without moving objects) and of bloom, until the host sends new ones
                Cameras.PostProcessing.Handle(new PostProcessingConfig { motionBlurIntensity = command[1].ToFloat(), bloomIntensity = command[2].ToFloat(), antialiasing = AntiAliasingMethod.SMAA });
                Cameras.MotionBlur.HasObjects = command.ElementAtOrDefault(3) != "camera";
                return "";
            case "motion": //motion name, see QaMotionBlur
                return await QaMotionBlur.Capture(this, _folder, command[1]);
            case "gpu":
                return await MeasureGpu();
            case "input": //input left_hand ax_button true, needs --stereo
                Vr.FakeHeadset.Instance.SetInput(command[1], command[2], command[3]);
                await WaitForHost();
                return "";
            case "controller": //controller left_hand x y z pitch yaw roll, in the room of the user
                var numbers = command.Skip(2).Select(i => i.ToFloat()).ToArray();
                Vr.FakeHeadset.Instance.MoveController(command[1], new Vector3(numbers[0], numbers[1], numbers[2]), new Vector3(numbers[3], numbers[4], numbers[5]));
                await WaitForHost();
                return "";
            case "shot":
                return await Capture(command[1], command[2].ToInt());
            case "draws":
                return WriteDrawList(command[1]);
            case "quit":
                RendererManager.Instance.RequestShutdown();
                return "";
            default:
                throw new ArgumentException("unknown command");
        }
    }

    /// <summary>
    /// Average and longest frame time in ms over 3 seconds, and the number of draw calls
    /// </summary>
    private async Task<string> MeasureSpeed()
    {
        var times = new List<double>();
        var start = Time.GetTicksUsec();
        for (var last = start; last - start < 3_000_000;)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            var now = Time.GetTicksUsec();
            times.Add((now - last) / 1000.0);
            last = now;
        }
        var draws = Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame);
        return System.FormattableString.Invariant($"{times.Average():0.00} {times.Max():0.00} {draws}");
    }

    /// <summary>
    /// Average time in ms the graphics card and the processor needed to draw the window, over 2 seconds
    /// </summary>
    private async Task<string> MeasureGpu()
    {
        var viewport = GetViewport().GetViewportRid();
        RenderingServer.ViewportSetMeasureRenderTime(viewport, true);
        await ToSignal(GetTree().CreateTimer(0.5), SceneTreeTimer.SignalName.Timeout);
        double gpu = 0, cpu = 0;
        var count = 0;
        for (var end = Time.GetTicksUsec() + 2_000_000; Time.GetTicksUsec() < end; count++)
        {
            await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            gpu += RenderingServer.ViewportGetMeasuredRenderTimeGpu(viewport);
            cpu += RenderingServer.ViewportGetMeasuredRenderTimeCpu(viewport);
        }
        RenderingServer.ViewportSetMeasureRenderTime(viewport, false);
        return System.FormattableString.Invariant($"{gpu / count:0.000} {cpu / count:0.000} {count}");
    }

    private async Task PressKeys(Key[] keys)
    {
        foreach (var key in keys)
        {
            Input.ParseInputEvent(KeyEvent(key, true));
            await WaitForHost();
        }
        foreach (var key in keys.Reverse())
            Input.ParseInputEvent(KeyEvent(key, false));
    }
    //resonite tells the left and right modifier keys apart
    private static InputEventKey KeyEvent(Key key, bool pressed) => new()
    {
        Device = Device, Keycode = key, PhysicalKeycode = key, Pressed = pressed,
        Location = key is Key.Ctrl or Key.Shift or Key.Alt or Key.Meta ? KeyLocation.Left : KeyLocation.Unspecified,
    };

    /// <summary>
    /// Waits long enough for the host to see an input, it runs at its own pace
    /// </summary>
    private async Task WaitForHost()
    {
        for (var i = 0; i < 6; i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    /// <summary>
    /// Saves consecutive frames as name_00.png, name_01.png... They're only encoded afterwards, so nothing is skipped in between
    /// </summary>
    private async Task<string> Capture(string name, int count)
    {
        var images = new List<Image>();
        for (var i = 0; i < count; i++)
        {
            await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            images.Add(GetViewport().GetTexture().GetImage());
        }
        for (var i = 0; i < count; i++) images[i].SavePng(Path.Combine(_folder, $"{name}_{i:00}.png"));
        return $"{count}";
    }

    private string WriteDrawList(string name)
    {
        var camera = GetViewport().GetCamera3D();
        var surfaces = new List<object>();
        foreach (var space in RendererManager.Instance.Spaces.Values)
        {
            if (!space.IsActive) continue;
            foreach (var mesh in space.Meshes.Concat(space.SkinnedMeshes))
            {
                if (!mesh.InstanceValid || !mesh.Base.IsVisibleInTree()) continue;
                var origin = mesh.Base.GlobalPosition;
                for (var i = 0; i < Math.Max(mesh.Mesh.SurfaceCount, mesh.Materials.Length); i++)
                {
                    surfaces.Add(new
                    {
                        space = space.Id,
                        overlay = space.IsOverlay,
                        instance = mesh.InstanceRid.Id,
                        skinned = mesh is SkinnedMeshInstance,
                        layer = mesh.Base.Layer?.ToString(),
                        position = Numbers(origin),
                        distance = camera.GlobalPosition.DistanceTo(origin),
                        sortingOrder = mesh.SortingOrder,
                        surface = i,
                        surfaces = mesh.Mesh.SurfaceCount,
                        material = Describe(mesh.Materials.ElementAtOrDefault(i)),
                        block = Describe(mesh.PropertyBlocks.ElementAtOrDefault(i)),
                    });
                }
            }
        }
        File.WriteAllText(Path.Combine(_folder, name + ".json"), JsonSerializer.Serialize(surfaces, JsonOptions));
        return $"{surfaces.Count}";
    }

    private static object Describe(MaterialInstance material)
    {
        if (material is null) return null;
        var variant = material.Variant;
        return new
        {
            id = material.MaterialRid.Id,
            shader = material.Shader?.Name,
            type = material.Type.ToString(),
            queue = material.RenderQueue,
            priority = material.RenderPriority,
            sourceBlend = material.SourceBlendProp,
            destinationBlend = material.DestinationBlendProp,
            blend = (variant & ShaderVariant.BlendModeMask).ToString(),
            cull = (int)(variant & ShaderVariant.CullModeMask) >> 3,
            zTest = (int)(variant & ShaderVariant.ZTestMask) >> 5,
            zWrite = (int)(variant & ShaderVariant.ZWriteMask) >> 7,
            stencil = new[] { material.StencilRef, material.StencilComp, material.StencilOp, material.StencilReadMask, material.StencilWriteMask },
            colorMask = material.ColorMask,
            parameters = material.Parameters.Where(i => i.Value.VariantType is not Variant.Type.Rid)
                .ToDictionary(i => i.Key.ToString(), i => i.Value.ToString()),
            textures = material.TextureIds.ToDictionary(i => MaterialManager.PropertyIdMap[i.Key].ToString(), i => Describe(i.Value)),
        };
    }

    private static object Describe(PropertyBlock block) => block is null ? null : new
    {
        parameters = block.Values.Where(i => i.Value.VariantType is not Variant.Type.Rid).ToDictionary(i => i.Key.ToString(), i => i.Value.ToString()),
        textures = block.TextureIds.ToDictionary(i => MaterialManager.PropertyIdMap[i.Key].ToString(), i => Describe(i.Value)),
    };

    private static object Describe(int packedId)
    {
        if (packedId == -1) return null; //video and desktop textures are negative too
        IdPacker<TextureAssetType>.Unpack(packedId, out var id, out var type);
        var entry = RendererManager.Instance.AssetManager.TextureManager.Get(packedId);
        return new
        {
            id,
            type = type.ToString(),
            found = entry is not null,
            size = entry is null ? null : $"{entry.Width}x{entry.Height}",
            format = entry?.Format.ToString(),
            mipmaps = entry?.MipmapCount,
            uploads = entry?.Uploads,
            incompleteUploads = entry?.IncompleteUploads,
        };
    }

    private static float[] Numbers(Vector3 v) => [v.X, v.Y, v.Z];
}
