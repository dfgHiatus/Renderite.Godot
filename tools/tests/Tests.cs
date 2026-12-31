using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using Godot;
using Renderite.Godot.Source;
using Renderite.Godot.Source.Helpers;
using Renderite.Shared;

/// <summary>
/// Started by run.py, which also makes the files
/// </summary>
public partial class Tests : SceneTree
{
    private static readonly string ShaderPath = $"C:/made/up/{string.Concat(Enumerable.Repeat("ab", 150))}/abc_0000001f/Unlit.shader";
    private int _checks, _failed;

    public override void _Initialize()
    {
        var folder = OS.GetCmdlineUserArgs()[0];
        Run("formats", TestFormats);
        var unpacked = File.ReadAllBytes(Path.Combine(folder, "unpacked"));
        foreach (var file in Directory.GetFiles(folder, "*.lzma")) Run(Path.GetFileName(file), () => TestLzma(file, unpacked));
        Run("random LZMA", TestRandomLzma);
        foreach (var file in Directory.GetFiles(folder, "*.bundle")) Run(Path.GetFileName(file), () => TestBundle(file));
        Run("shader names", () => TestIdentity(folder));
        GD.Print(_failed == 0 ? $"all {_checks} checks passed" : $"{_failed} of {_checks} checks FAILED");
        Quit(_failed == 0 ? 0 : 1);
    }

    private void Run(string name, Action test)
    {
        try
        {
            test();
        }
        catch (Exception ex)
        {
            Check(false, $"{name}: {ex}");
        }
    }

    private void Check(bool ok, string text)
    {
        _checks++;
        if (ok) return;
        //the rest is likely the same
        if (++_failed <= 20) GD.Print($"FAILED: {text}");
    }

    private void TestFormats()
    {
        foreach (var format in Enum.GetValues<TextureFormat>())
        {
            var expected = format.ToGodotAll();
            if (expected == (Image.Format)(-1)) continue;
            foreach (var (width, height) in new[] { (8, 8), (16, 4), (5, 7), (1, 1) })
            {
                var size = ImageHelpers.GetDstImageSize(width, height, expected, out _, 0);
                var real = Image.CreateEmpty(width, height, false, expected).GetData().Length;
                Check(size == real, $"{format} {width}x{height} has {size} bytes, godot's has {real}");
                var image = ImageHelpers.Create(width, height, false, format, new byte[real]);
                Check(!image.IsEmpty() && image.GetFormat() == expected && image.GetSize() == new Vector2I(width, height), $"{format} {width}x{height} makes a wrong image");
            }
        }
        foreach (var format in new[] { TextureFormat.ARGB32, TextureFormat.BGRA32, TextureFormat.ARGBHalf }) TestColors(format);

        var levels = ImageHelpers.GetDstImageSize(8, 8, Image.Format.Rgba8, out _, -1);
        Check(ImageHelpers.Create(8, 8, true, TextureFormat.BGRA32, new byte[levels]).HasMipmaps(), "BGRA32 loses its mipmaps");
        Check(!TextureFormat.BGR565.Supported() && !TextureFormat.ARGBFloat.Supported(), "BGR565 and ARGBFloat can't be converted");
    }

    private void TestColors(TextureFormat format)
    {
        const int width = 5, height = 7;
        var colors = Enumerable.Range(0, width * height).Select(i => new Color(i / 64f, i / 128f + 0.5f, 1 - i / 64f, 0.3f + i / 128f)).ToArray();
        var data = colors.SelectMany(c => format is TextureFormat.BGRA32 ? new[] { c.B, c.G, c.R, c.A } : [c.A, c.R, c.G, c.B])
            .SelectMany(v => format is TextureFormat.ARGBHalf ? BitConverter.GetBytes((Half)v) : [(byte)Mathf.RoundToInt(v * 255)]).ToArray();
        var image = ImageHelpers.Create(width, height, false, format, data);
        for (var i = 0; i < colors.Length; i++)
        {
            var (color, expected) = (image.GetPixel(i % width, i / width), colors[i]);
            var difference = color - expected;
            Check(new[] { difference.R, difference.G, difference.B, difference.A }.All(d => Mathf.Abs(d) < 0.003f), $"{format} pixel {i} is {color} instead of {expected}");
        }
    }

    private void TestLzma(string file, byte[] expected)
    {
        var name = Path.GetFileName(file);
        var data = File.ReadAllBytes(file);
        LzmaDecoder Start(int end) => new(data.AsSpan(0, 5), data, 5, end, expected.Length);
        var decoder = Start(data.Length);
        decoder.DecodeUntil(1000);
        Check(decoder.Output.Length >= 1000 && !decoder.Finished, $"{name} isn't unpacked in steps");
        decoder.DecodeUntil(int.MaxValue);
        Check(decoder.Finished && decoder.Output.SequenceEqual(expected), $"{name} is unpacked wrong");

        var cutOff = false;
        try
        {
            Start(data.Length / 2).DecodeUntil(int.MaxValue);
        }
        catch (EndOfStreamException)
        {
            cutOff = true;
        }
        Check(cutOff, $"nobody notices that {name} is cut off");
    }

    private void TestRandomLzma()
    {
        var random = new Random(1);
        for (var i = 0; i < 300; i++)
        {
            var data = new byte[random.Next(3000)];
            random.NextBytes(data);
            //otherwise it stops at the first byte
            if (data.Length > 0) data[0] = 0;
            Damaged($"random LZMA {i}", () => new LzmaDecoder([93, 0, 0, 8, 0], data, 0, data.Length, 1 << 20).DecodeUntil(1 << 20));
        }
    }

    private void TestBundle(string file)
    {
        var random = new Random(1);
        var name = Path.GetFileName(file);
        var data = File.ReadAllBytes(file);
        Check(UnityBundle.FindShaderPath(file, _ => true) == ShaderPath, $"{name} has another path");
        Check(UnityBundle.FindShaderPath(data, _ => false) is null, $"{name} has a path that wasn't accepted");

        void Find(string damage, byte[] bytes) => Damaged($"{name} {damage}", () => UnityBundle.FindShaderPath(bytes, _ => true));
        for (var length = 0; length < data.Length; length += length < 300 ? 1 : 37) Find($"cut off at {length}", data[..length]);
        //all sizes are near the start, or in the list at the end
        foreach (var position in Enumerable.Range(8, 200).Concat(Enumerable.Range(data.Length - 60, 57)))
            foreach (var size in new uint[] { 0, 1, 0x00FFFFFF, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFF })
            {
                var changed = data.ToArray();
                BinaryPrimitives.WriteUInt32BigEndian(changed.AsSpan(position), size);
                Find($"with {size} at {position}", changed);
            }
        for (var i = 0; i < 300; i++)
        {
            var changed = data.ToArray();
            for (var count = random.Next(1, 5); count > 0; count--) changed[random.Next(8, changed.Length)] = (byte)random.Next(256);
            Find($"with random changes {i}", changed);
            random.NextBytes(changed.AsSpan(random.Next(8, changed.Length)));
            Find($"with a random end {i}", changed);
        }
    }

    /// <summary>
    /// Damaged files may only cause these exceptions. run.py notices if it hangs
    /// </summary>
    private void Damaged(string name, Action read)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        Exception wrong = null;
        try
        {
            read();
        }
        catch (Exception ex)
        {
            if (ex is not (IOException or InvalidDataException)) wrong = ex;
        }
        var megabytes = GC.GetAllocatedBytesForCurrentThread() - before >> 20;
        Check(wrong is null, $"{name}: {wrong}");
        //16 MB is the largest file, the buffer grows by doubling
        Check(megabytes <= 48, $"{name} needs {megabytes} MB");
    }

    private void TestIdentity(string folder)
    {
        var text = ShaderIdentity.Resolve(Path.Combine(folder, "lzma.bundle"), out var warning);
        Check(text.StartsWith("Unlit ") && text.Split(' ').Length == 6 && warning is not null, $"the shader is \"{text}\", warning: {warning}");
        foreach (var file in new[] { "unpacked", "missing" })
            Check(ShaderIdentity.Resolve(Path.Combine(folder, file), out warning) == "Unknown " && warning is not null, $"no warning for a file that's {file}");
    }
}
