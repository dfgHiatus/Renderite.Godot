using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using Renderite.Godot.Source.Cameras;
using Renderite.Godot.Source.Helpers;
using Renderite.Godot.Source.Splats;
using Environment = Godot.Environment;

namespace Renderite.Godot.Source;

/// <summary>
/// The renderer's side of tools/occlusion.py, in a scene of its own without the game
/// </summary>
public partial class QaOcclusion : Node
{
    public class MeshInfo { public float[] positions { get; set; } public int[] indices { get; set; } }
    public class ObjectInfo { public int mesh { get; set; } public string kind { get; set; } public float[] color { get; set; } }
    public class CaseInfo
    {
        public string name { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public float[] position { get; set; }
        public float[] target { get; set; }
        public float fov { get; set; }
        public float size { get; set; }
        public float near { get; set; }
        public float far { get; set; }
        public float intensity { get; set; }
        public bool main { get; set; }
        public ObjectInfo[] objects { get; set; }
    }
    public class CasesInfo { public MeshInfo[] meshes { get; set; } public CaseInfo[] cases { get; set; } }

    //"late" is what SplatMarks does with materials
    private const string Shader = """
        shader_type spatial;
        render_mode unshaded, cull_disabled, fog_disabled OPTIONS;
        STENCIL
        uniform vec4 color;
        void fragment() { ALBEDO = color.rgb; ALPHA_LINE }
        """;

    private SubViewport _viewport;
    private Camera3D _camera;

    public override void _Ready() => _ = Run();

    private async Task Run()
    {
        try
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame); //until Main is ready
            var arguments = OS.GetCmdlineUserArgs();
            var folder = arguments[0];
            var cases = JsonSerializer.Deserialize<CasesInfo>(File.ReadAllText(Path.Combine(folder, "cases.json")));
            _viewport = new SubViewport { RenderTargetUpdateMode = SubViewport.UpdateMode.Always, World3D = Main.Instance.GetWorld3D(), UseHdr2D = true };
            AddChild(_viewport);
            _camera = new Camera3D
            {
                Environment = new Environment
                {
                    BackgroundMode = Environment.BGMode.Color, BackgroundColor = new Color(0.25f, 0.5f, 0.75f), AmbientLightSource = Environment.AmbientSource.Disabled,
                    ReflectedLightSource = Environment.ReflectionSource.Disabled, TonemapMode = Environment.ToneMapper.Linear,
                },
            };
            _viewport.AddChild(_camera);
            foreach (var info in cases.cases) await Render(info, cases.meshes, folder, arguments.Contains("times"));
        }
        catch (Exception e)
        {
            GD.PrintErr(e);
            System.Environment.ExitCode = 1;
        }
        AmbientOcclusion.Remove(_camera.GetCameraRid());
        CameraEffects.Free();
        GetTree().Quit();
    }

    private async Task Render(CaseInfo info, MeshInfo[] meshes, string folder, bool times)
    {
        var root = new Node3D();
        Main.Instance.AddChild(root);
        foreach (var item in info.objects)
        {
            using var arrays = new global::Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            var source = meshes[item.mesh];
            arrays[(int)Mesh.ArrayType.Vertex] = Enumerable.Range(0, source.positions.Length / 3).Select(i => Position(source.positions, i)).ToArray();
            arrays[(int)Mesh.ArrayType.Index] = source.indices;
            var mesh = new ArrayMesh();
            mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
            var code = Shader.Replace("OPTIONS", item.kind == "transparent" ? ", depth_draw_never" : "")
                .Replace("STENCIL", item.kind == "late" ? $"stencil_mode write, compare_always, {SplatMarks.Value};" : "")
                .Replace("ALPHA_LINE", item.kind == "transparent" ? "ALPHA = color.a;" : "");
            var material = new ShaderMaterial { Shader = new Shader { Code = code } };
            material.SetShaderParameter("color", new Vector4(item.color[0], item.color[1], item.color[2], item.color[3]));
            root.AddChild(new MeshInstance3D { Mesh = mesh, MaterialOverride = material });
        }
        SplatMarks.EnabledForTests = info.objects.Any(i => i.kind == "late");
        _viewport.Size = new Vector2I(info.width, info.height);
        _camera.Projection = info.size > 0f ? Camera3D.ProjectionType.Orthogonal : Camera3D.ProjectionType.Perspective;
        if (info.size > 0f) _camera.Size = info.size * 2f;
        else _camera.Fov = info.fov;
        _camera.Near = info.near;
        _camera.Far = info.far;
        _camera.LookAtFromPosition(Position(info.position, 0), Position(info.target, 0));
        AmbientOcclusion.Set(_camera.GetCameraRid(), info.intensity, info.main, true);
        await Frames(4);
        if (times) await Measure(info);
        var image = _viewport.GetTexture().GetImage();
        image.Convert(Image.Format.Rgbf);
        File.WriteAllBytes(Path.Combine(folder, "godot", info.name + ".raw"), image.GetData());
        root.Free();
        await Frames(1);
    }

    private async Task Measure(CaseInfo info)
    {
        var viewport = _viewport.GetViewportRid();
        RenderingServer.ViewportSetMeasureRenderTime(viewport, true);
        foreach (var intensity in (float[])[0f, info.intensity, 0f, info.intensity])
        {
            AmbientOcclusion.Set(_camera.GetCameraRid(), intensity, info.main, true);
            await Frames(20);
            var card = new System.Collections.Generic.List<double>();
            var processor = new System.Collections.Generic.List<double>();
            for (var i = 0; i < 200; i++)
            {
                await Frames(1);
                card.Add(RenderingServer.ViewportGetMeasuredRenderTimeGpu(viewport));
                processor.Add(RenderingServer.ViewportGetMeasuredRenderTimeCpu(viewport));
            }
            GD.Print(FormattableString.Invariant($"TIME {info.name} {info.width}x{info.height} intensity {intensity}: graphics card {card.Order().ElementAt(100):0.000} ms, processor {processor.Order().ElementAt(100):0.000} ms"));
        }
        RenderingServer.ViewportSetMeasureRenderTime(viewport, false);
    }

    private async Task Frames(int count)
    {
        for (var i = 0; i < count; i++) await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
    }
    private static Vector3 Position(float[] values, int index) => new(-values[index * 3], values[index * 3 + 1], values[index * 3 + 2]);
}
