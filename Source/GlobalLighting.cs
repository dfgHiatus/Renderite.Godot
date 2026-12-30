using Godot;
using Renderite.Godot.Source.Helpers;
using Renderite.Godot.Source.Scene;
using Renderite.Shared;

namespace Renderite.Godot.Source;

/// <summary>
/// Passes lighting that shaders can't read themselves to them, as global uniforms (declared in the project settings).
/// Unity's toon shaders need it: they bend their lights towards the ambient light, and use it as a light if there's no sun
/// </summary>
public static class GlobalLighting
{
    private static readonly StringName AmbientDirection = "renderite_ambient_direction";
    private static readonly StringName AmbientColor = "renderite_ambient_color";
    private static readonly StringName MainLight = "renderite_main_light";
    private static Vector3 _ambientDirection;
    private static Vector3 _ambientColor;
    private static Vector4 _mainLight;

    public static void Apply(RenderSpace space)
    {
        Apply(space.AmbientLight, FindMainLight(space));
        ApplyAmbient(space.AmbientLight);
    }

    private static readonly StringName[] Ambient = ["renderite_ambient_r", "renderite_ambient_g", "renderite_ambient_b"];
    private static readonly Projection[] _ambient = new Projection[3];

    /// <summary>
    /// Creates the global uniforms that aren't declared in the project settings. Shaders that use them can't be compiled before
    /// </summary>
    public static void Initialize()
    {
        foreach (var name in Ambient) RenderingServer.GlobalShaderParameterAdd(name, RenderingServer.GlobalShaderParameterType.Mat4, new Projection(Vector4.Zero, Vector4.Zero, Vector4.Zero, Vector4.Zero));
        RenderingServer.GlobalShaderParameterAdd(Cameras.ScreenReflections.ParameterName, RenderingServer.GlobalShaderParameterType.Bool, false);
    }

    /// <summary>
    /// The whole ambient light, see ResoniteProbes.gdshaderinc
    /// </summary>
    private static void ApplyAmbient(RenderSH2 ambient)
    {
        for (var i = 0; i < 3; i++)
        {
            float Get(RenderVector3 color) => i switch { 0 => color.x, 1 => color.y, _ => color.z };
            var constant = Get(ambient.sh0) * 0.2820948f;
            //x is flipped
            var linear = new Vector3(-Get(ambient.sh3), Get(ambient.sh1), Get(ambient.sh2)) * (0.48860252f * 0.5f);
            float xy = -Get(ambient.sh4) * (1.0925485f * 0.5f), yz = Get(ambient.sh5) * (1.0925485f * 0.5f), xz = -Get(ambient.sh7) * (1.0925485f * 0.5f);
            float zz = Get(ambient.sh6) * 0.31539157f, xx = Get(ambient.sh8) * 0.54627424f;
            var matrix = new Projection(
                new Vector4(xx, xy, xz, linear.X),
                new Vector4(xy, -xx, yz, linear.Y),
                new Vector4(xz, yz, 3f * zz, linear.Z),
                new Vector4(linear.X, linear.Y, linear.Z, constant - zz));
            if (matrix == _ambient[i]) continue;
            _ambient[i] = matrix;
            RenderingServer.GlobalShaderParameterSet(Ambient[i], matrix);
        }
    }

    /// <param name="ambient">RenderSpaceUpdate.ambientLight</param>
    /// <param name="mainLight">Direction towards the brightest directional light, zero if there is none</param>
    public static void Apply(RenderSH2 ambient, Vector3 mainLight)
    {
        //the sum of xyz of unity_SHAr, unity_SHAg and unity_SHAb. linear coefficients are in the order y, z, x
        var direction = new Vector3(-Sum(ambient.sh3), Sum(ambient.sh1), Sum(ambient.sh2)) * 0.48860252f;
        if (direction != _ambientDirection)
        {
            _ambientDirection = direction;
            RenderingServer.GlobalShaderParameterSet(AmbientDirection, direction);
        }

        //ShadeSH9(0, 1, 0, 1)
        var color = ambient.sh0.ToGodotLiteral() * 0.2820948f + ambient.sh1.ToGodotLiteral() * 0.48860252f
            - ambient.sh6.ToGodotLiteral() * 0.31539157f - ambient.sh8.ToGodotLiteral() * 0.54627424f;
        color = color.Max(0);
        if (color != _ambientColor)
        {
            _ambientColor = color;
            RenderingServer.GlobalShaderParameterSet(AmbientColor, color);
        }

        var light = mainLight == Vector3.Zero ? Vector4.Zero : new Vector4(mainLight.X, mainLight.Y, mainLight.Z, 1);
        if (light == _mainLight) return;
        _mainLight = light;
        RenderingServer.GlobalShaderParameterSet(MainLight, light);
    }

    private static float Sum(RenderVector3 color) => color.x + color.y + color.z;

    private static Vector3 FindMainLight(RenderSpace space)
    {
        var brightest = 0f;
        var direction = Vector3.Zero;
        foreach (var light in space.Lights)
        {
            if (light.Type != RenderingServer.LightType.Directional || light.Brightness <= brightest || !light.Base.IsVisibleInTree()) continue;
            brightest = light.Brightness;
            direction = -light.Base.GlobalBasis.Z.Normalized();
        }
        return direction;
    }
}
