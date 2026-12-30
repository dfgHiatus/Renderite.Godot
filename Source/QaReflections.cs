using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using Renderite.Godot.Source.Cameras;
using Environment = Godot.Environment;
using File = System.IO.File;
using Path = System.IO.Path;

namespace Renderite.Godot.Source;

/// <summary>
/// The renderer's side of tools/reflections.py: the scene of tools/reflections/ReflectionCompare.cs.txt in godot, without the game.
/// Writes linear half floats
/// </summary>
public partial class QaReflections : Node
{
    private readonly Dictionary<bool, Shader> _shaders = new();
    private Cubemap _probe;
    private SubViewport _viewport;
    private Camera3D _camera;

    public override void _Ready() => _ = Run();

    private async Task Run()
    {
        try
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            var folder = OS.GetCmdlineUserArgs()[0];
            RuntimeHelpers.RunClassConstructor(typeof(ShaderInstance).TypeHandle);
            var ambient = new Projection(Vector4.Zero, Vector4.Zero, Vector4.Zero, new Vector4(0f, 0f, 0f, 0.05f));
            foreach (var name in new[] { "r", "g", "b" }) RenderingServer.GlobalShaderParameterSet($"renderite_ambient_{name}", ambient);
            CreateScene();

            (string name, Vector3 position, float pitch, float yaw)[] views = [("front", new(0, 1.6f, -3), 8, 0), ("low", new(-1, 0.5f, -2), 2, 10), ("high", new(2, 4, -2), 35, -10)];
            foreach (var size in new Vector2I[] { new(1600, 900), new(512, 512) })
                foreach (var view in views)
                {
                    Place(view.position, view.pitch, view.yaw);
                    _viewport.Size = size;
                    foreach (var mode in new[] { "off", "data", "on" })
                    {
                        ScreenReflections.Set(_camera.GetCameraRid(), mode == "on");
                        RenderingServer.GlobalShaderParameterSet(ScreenReflections.ParameterName, mode != "off");
                        await Frames(mode == "on" ? 60 : 4);
                        double gpu = 0;
                        for (var i = 0; i < 60; i++)
                        {
                            await Frames(1);
                            gpu += RenderingServer.ViewportGetMeasuredRenderTimeGpu(_viewport.GetViewportRid());
                        }
                        GD.Print($"QA {view.name} {size.X}x{size.Y} {mode}: {gpu / 60:0.000} ms on the graphics card");
                        Save(Path.Combine(folder, $"godot_{view.name}_{size.X}_{mode}.bin"));
                    }
                    if (view.name != "front" || size.X != 1600) continue;
                    //while turning, 1.5 degrees per frame
                    for (var i = 0; i < 8; i++)
                    {
                        Place(view.position, view.pitch, view.yaw + i * 1.5f);
                        await Frames(1);
                    }
                    Save(Path.Combine(folder, "godot_turning_1600_on.bin"));
                }
        }
        catch (Exception e)
        {
            GD.PrintErr(e);
        }
        ScreenReflections.Free();
        CameraEffects.Free();
        GetTree().Quit();
    }

    private void Save(string path)
    {
        using var image = _viewport.GetTexture().GetImage();
        if (image.GetFormat() is not (Image.Format.Rgbah or Image.Format.Rgbh)) throw new InvalidOperationException($"The picture is {image.GetFormat()}");
        File.WriteAllBytes(path, image.GetData());
    }
    private async Task Frames(int count)
    {
        for (var i = 0; i < count; i++) await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
    }

    //unity's coordinates and angles
    private static Vector3 Position(float x, float y, float z) => new(-x, y, z);
    private static Vector3 Forward(float pitch, float yaw)
    {
        var (a, b) = (Mathf.DegToRad(pitch), Mathf.DegToRad(yaw));
        return Position(Mathf.Sin(b) * Mathf.Cos(a), -Mathf.Sin(a), Mathf.Cos(b) * Mathf.Cos(a));
    }
    private void Place(Vector3 position, float pitch, float yaw)
    {
        var start = Position(position.X, position.Y, position.Z);
        _camera.LookAtFromPosition(start, start + Forward(pitch, yaw));
    }

    private void CreateScene()
    {
        var faces = new global::Godot.Collections.Array<Image>(Enumerable.Range(0, 6).Select(_ =>
        {
            var image = Image.CreateEmpty(16, 16, true, Image.Format.Rgbah);
            image.Fill(new Color(0.1f, 0.2f, 0.4f));
            image.GenerateMipmaps();
            return image;
        }));
        _probe = new Cubemap();
        _probe.CreateFromImages(faces);

        _viewport = new SubViewport { UseHdr2D = true, OwnWorld3D = false, RenderTargetUpdateMode = SubViewport.UpdateMode.Always, World3D = Main.Instance.GetWorld3D() };
        AddChild(_viewport);
        RenderingServer.ViewportSetMeasureRenderTime(_viewport.GetViewportRid(), true);
        _camera = new Camera3D
        {
            Near = 0.05f, Far = 2048f, Fov = 60f,
            Environment = new Environment
            {
                BackgroundMode = Environment.BGMode.Color, BackgroundColor = Colors.Black, AmbientLightSource = Environment.AmbientSource.Disabled,
                ReflectedLightSource = Environment.ReflectionSource.Disabled, TonemapMode = Environment.ToneMapper.Linear,
            },
        };
        _viewport.AddChild(_camera);
        var light = new DirectionalLight3D { LightEnergy = 0.5f };
        Main.Instance.AddChild(light);
        light.LookAtFromPosition(Vector3.Zero, Forward(50, 30));

        float[] smoothness = [1f, 0.8f, 0.6f, 0.4f, 0.2f, 0.9f, 0.6f];
        Color[] emission = [new(1f, 0.1f, 0.1f), new(0.1f, 1f, 0.1f), new(0.1f, 0.2f, 1f)];
        for (var i = 0; i < 7; i++)
        {
            Add(new BoxMesh(), Position(-6 + 2 * i, -0.05f, 5), new Vector3(2, 0.1f, 14), i < 5 ? new Color(0.3f, 0.3f, 0.3f) : new Color(0.9f, 0.6f, 0.2f), i < 5 ? 0 : 1, smoothness[i]);
            Add(new BoxMesh(), Position(-6 + 2 * i, 1, 7), new Vector3(1, 2, 1), new Color(0.5f, 0.5f, 0.5f), 0, 0.3f, emission[i % 3]);
        }
        Add(new BoxMesh(), Position(0, 2, 12.5f), new Vector3(14, 4, 0.2f), new Color(0.8f, 0.8f, 0.8f), 0, 0);
        Add(new SphereMesh(), Position(1, 1, 4), Vector3.One * 1.6f, new Color(0.9f, 0.9f, 0.9f), 1, 0.9f);
    }

    //colors are linear
    private void Add(Mesh mesh, Vector3 position, Vector3 scale, Color color, float metallic, float smoothness, Color? emission = null)
    {
        if (!_shaders.TryGetValue(emission is not null, out var shader))
        {
            var code = ResourceLoader.Load<Shader>("res://Resources/Shaders/PBSMetallic.gdshader").Code;
            _shaders[emission is not null] = shader = new Shader { Code = emission is null ? code : "#define _EMISSION\n" + code };
        }
        var material = new ShaderMaterial { Shader = shader };
        material.SetShaderParameter("_Color", color.LinearToSrgb());
        material.SetShaderParameter("_Metallic", metallic);
        material.SetShaderParameter("_Glossiness", smoothness);
        if (emission is { } value) material.SetShaderParameter("_EmissionColor", value);
        material.SetShaderParameter(ReflectionProbes.CountParameter, 1);
        material.SetShaderParameter("renderite_probe0", _probe);
        material.SetShaderParameter("renderite_probe0_data", new Projection(new Vector4(-1e4f, -1e4f, -1e4f, 1f), new Vector4(1e4f, 1e4f, 1e4f, 1f), Vector4.Zero, Vector4.Zero));
        Main.Instance.AddChild(new MeshInstance3D { Mesh = mesh, Position = position, Scale = scale, MaterialOverride = material, CastShadow = GeometryInstance3D.ShadowCastingSetting.Off });
    }
}
