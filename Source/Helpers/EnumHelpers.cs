using System;
using System.ComponentModel;
using Godot;
using Renderite.Shared;

namespace Renderite.Godot.Source.Helpers;

public static class EnumHelpers
{
    public static RenderingServer.ShadowCastingSetting ToGodot(this ShadowCastMode mode) =>
        mode switch
        {
            ShadowCastMode.Off => RenderingServer.ShadowCastingSetting.Off,
            ShadowCastMode.On => RenderingServer.ShadowCastingSetting.On,
            ShadowCastMode.ShadowOnly => RenderingServer.ShadowCastingSetting.ShadowsOnly,
            ShadowCastMode.DoubleSided => RenderingServer.ShadowCastingSetting.DoubleSided,
            _ => RenderingServer.ShadowCastingSetting.Off,
        };
    public static RenderingServer.LightType ToGodot(this LightType type) =>
        type switch
        {
            LightType.Point => RenderingServer.LightType.Omni,
            LightType.Directional => RenderingServer.LightType.Directional,
            LightType.Spot => RenderingServer.LightType.Spot,
            _ => RenderingServer.LightType.Omni,
        };

    public static RenderingServer.PrimitiveType ToGodot(this SubmeshTopology type) =>
        type switch
        {
            SubmeshTopology.Points => RenderingServer.PrimitiveType.Points,
            _ => RenderingServer.PrimitiveType.Triangles,
        };
    /// <summary>
    /// What the host can use for textures. The colors of gaussian splats can be BC7 without asking
    /// </summary>
    public static bool Supported(this TextureFormat format) => format is not TextureFormat.BC7 && format.ToGodotAll() != (Image.Format)(-1) && SupportedByGpu(format);
    //godot can unpack these itself, but then the host picks them over ones the gpu can really use, with 4 times the memory and different normal maps
    private static bool SupportedByGpu(TextureFormat format) => format switch
    {
        TextureFormat.ETC2_RGB or TextureFormat.ETC2_RGBA1 or TextureFormat.ETC2_RGBA8 => Etc2.Value,
        TextureFormat.ASTC_4x4 or TextureFormat.ASTC_8x8 => Astc.Value,
        _ => true,
    };
    private static readonly Lazy<bool> Etc2 = new(() => RenderingServer.HasOsFeature("etc2"));
    private static readonly Lazy<bool> Astc = new(() => RenderingServer.HasOsFeature("astc"));
    public static Image.Format ToGodot(this TextureFormat format) => 
        format switch
        {
            TextureFormat.Alpha8 => Image.Format.L8,
            TextureFormat.R8 => Image.Format.R8,
            TextureFormat.RGB24 => Image.Format.Rgb8,
            TextureFormat.RGBA32 => Image.Format.Rgba8,
            TextureFormat.RGB565 => Image.Format.Rgb565,
            TextureFormat.RGBAHalf => Image.Format.Rgbah,
            TextureFormat.RHalf => Image.Format.Rh,
            TextureFormat.RGHalf => Image.Format.Rgh,
            TextureFormat.RGBAFloat => Image.Format.Rgbaf,
            TextureFormat.RFloat => Image.Format.Rf,
            TextureFormat.RGFloat => Image.Format.Rgf,
            TextureFormat.BC1 => Image.Format.Dxt1, //TODO: these names are fucking weird, is this correct?
            TextureFormat.BC2 => Image.Format.Dxt3,
            TextureFormat.BC3 => Image.Format.Dxt5,
            TextureFormat.BC7 => Image.Format.BptcRgba,
            //TextureFormat.BC4 => Image.Format.RgtcR,
            //TextureFormat.BC5 => Image.Format.RgtcRg,
            TextureFormat.BC6H => Image.Format.BptcRgbfu,
            TextureFormat.ETC2_RGB => Image.Format.Etc2Rgb8,
            TextureFormat.ETC2_RGBA1 => Image.Format.Etc2Rgb8A1,
            TextureFormat.ETC2_RGBA8 => Image.Format.Etc2Rgba8,
            TextureFormat.ASTC_4x4 => Image.Format.Astc4X4,
            TextureFormat.ASTC_8x8 => Image.Format.Astc8X8,
            _ => (Image.Format)(-1)
        };
    public static Image.Format ToGodotAll(this TextureFormat format) => 
        format switch
        {
            TextureFormat.Alpha8 => Image.Format.L8,
            TextureFormat.R8 => Image.Format.R8,
            TextureFormat.RGB24 => Image.Format.Rgb8,
            TextureFormat.RGBA32 or TextureFormat.BGRA32 or TextureFormat.ARGB32 => Image.Format.Rgba8,
            TextureFormat.RGB565 => Image.Format.Rgb565,
            TextureFormat.RGBAHalf or TextureFormat.ARGBHalf => Image.Format.Rgbah,
            TextureFormat.RHalf => Image.Format.Rh,
            TextureFormat.RGHalf => Image.Format.Rgh,
            TextureFormat.RGBAFloat => Image.Format.Rgbaf,
            TextureFormat.RFloat => Image.Format.Rf,
            TextureFormat.RGFloat => Image.Format.Rgf,
            TextureFormat.BC1 => Image.Format.Dxt1, //TODO: these names are fucking weird, is this correct?
            TextureFormat.BC2 => Image.Format.Dxt3,
            TextureFormat.BC3 => Image.Format.Dxt5,
            TextureFormat.BC7 => Image.Format.BptcRgba,
            //TextureFormat.BC4 => Image.Format.RgtcR,
            //TextureFormat.BC5 => Image.Format.RgtcRg,
            TextureFormat.BC6H => Image.Format.BptcRgbfu,
            TextureFormat.ETC2_RGB => Image.Format.Etc2Rgb8,
            TextureFormat.ETC2_RGBA1 => Image.Format.Etc2Rgb8A1,
            TextureFormat.ETC2_RGBA8 => Image.Format.Etc2Rgba8,
            TextureFormat.ASTC_4x4 => Image.Format.Astc4X4,
            TextureFormat.ASTC_8x8 => Image.Format.Astc8X8,
            _ => (Image.Format)(-1)
        };
    public static Chirality ToGodot(XRPositionalTracker.TrackerHand hand) => hand switch
    {
        XRPositionalTracker.TrackerHand.Unknown => throw new InvalidEnumArgumentException(),
        XRPositionalTracker.TrackerHand.Left => Chirality.Left,
        XRPositionalTracker.TrackerHand.Right => Chirality.Right,
        XRPositionalTracker.TrackerHand.Max => throw new InvalidEnumArgumentException(),
        _ => throw new InvalidEnumArgumentException(),
    };
    /// <summary>
    /// Godot decides by shader uniform whether a texture is decoded from sRGB, unity by texture. The shaders use these flags to
    /// correct the ones where that differs. Only formats that have an sRGB variant are ever decoded, in both
    /// </summary>
    public static TextureFlags Convert(TextureFormat format, ColorProfile profile)
    {
        switch (format)
        {
            case TextureFormat.RGB24:
            case TextureFormat.RGBA32:
            case TextureFormat.ARGB32:
            case TextureFormat.BGRA32:
            case TextureFormat.BC1:
            case TextureFormat.BC2:
            case TextureFormat.BC3:
            case TextureFormat.BC7:
                return profile == ColorProfile.Linear ? TextureFlags.ProfileLinear : TextureFlags.ProfileSRGB;
            default:
                return TextureFlags.ProfileNone;
        }
    }
    public static TextureFlags Convert(TextureFilterMode filter, TextureWrapMode wrapU, TextureWrapMode wrapV)
    {
        var result = (TextureFlags)0;
        result |= filter switch
        {
            TextureFilterMode.Point => TextureFlags.FilterNearest,
            TextureFilterMode.Anisotropic => TextureFlags.FilterAnisotropic,
            _ => TextureFlags.FilterLinear,
        };
        result |= wrapU switch
        {
            TextureWrapMode.Clamp => TextureFlags.UWrapClamp,
            TextureWrapMode.Mirror => TextureFlags.UWrapMirror,
            TextureWrapMode.MirrorOnce => TextureFlags.UWrapMirrorOnce,
            _ => TextureFlags.UWrapRepeat,
        };
        result |= wrapV switch
        {
            TextureWrapMode.Clamp => TextureFlags.VWrapClamp,
            TextureWrapMode.Mirror => TextureFlags.VWrapMirror,
            TextureWrapMode.MirrorOnce => TextureFlags.VWrapMirrorOnce,
            _ => TextureFlags.VWrapRepeat,
        };
        return result;
    }
}
