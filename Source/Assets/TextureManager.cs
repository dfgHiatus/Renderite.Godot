using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Renderite.Godot.Source.Desktop;
using Renderite.Godot.Source.Helpers;
using Renderite.Godot.Source.SharedMemory;
using Renderite.Godot.Source.Video;
using Renderite.Shared;

namespace Renderite.Godot.Source;

[Flags]
public enum TextureFlags
{
    UWrap = 0b0000_0000_0000_0011, //3
    VWrap = 0b0000_0000_0000_1100, //12
    Filter = 0b0000_0000_0011_0000, //48
    Profile = 0b0000_0000_1100_0000, //192
    
    UWrapRepeat = 0,
    UWrapClamp = 1 << 0,
    UWrapMirror = 2 << 0,
    UWrapMirrorOnce = 3 << 0,
    
    VWrapRepeat = 0,
    VWrapClamp = 1 << 2,
    VWrapMirror = 2 << 2,
    VWrapMirrorOnce = 3 << 2,
    
    FilterNearest = 0,
    FilterLinear = 1 << 4,
    FilterAnisotropic = 2 << 4,

    //whether the data is sRGB encoded. not set for formats that never get decoded, those are always used as they are
    ProfileNone = 0,
    ProfileLinear = 1 << 6,
    ProfileSRGB = 2 << 6,

    //unity's textures start at the bottom, but godot's render textures at the top
    FlipV = 1 << 8,
    //mirrors are drawn the other way around, see CameraPortalInstance
    FlipU = 1 << 9,
    //a mirror that has another texture for the right eye, see RenderTextureEntry.RightEye
    RightEye = 1 << 10,
}
public class TextureEntry
{
    public Rid Rid;
    public TextureFlags Flags;

    public event Action<TextureEntry> FlagsChanged = _ => { };
    public void InvokeFlagsChanged() => FlagsChanged.Invoke(this);

    public int Width;
    public int Height;
    public int Depth;
    public int MipmapCount;
    public TextureFormat Format;

    public bool Instantiated;

    public int Uploads;
    /// <summary>
    /// Uploads with less data than the full size level needs
    /// </summary>
    public int IncompleteUploads;
    /// <summary>
    /// The faces of the levels of a cubemap that have been sent, until all of them are there
    /// </summary>
    public readonly Dictionary<int, byte[][]> CubemapLevels = [];
}
public class TextureManager
{
    //cameras and materials can use one before its format arrives, on different threads
    private readonly ConcurrentDictionary<int, Lazy<RenderTextureEntry>> _renderTextures = new();
    /// <summary>
    /// Only for closing, see AssetManager.FreeAll
    /// </summary>
    public void FreeAll()
    {
        foreach (var entry in _renderTextures.Values)
            if (entry.IsValueCreated) entry.Value.Free();
        _renderTextures.Clear();
        foreach (var entries in new[] { Texture2Ds, Texture3Ds, Cubemaps })
        {
            foreach (var entry in entries.Values)
                if (entry.Rid.IsValid) RenderingServer.FreeRid(entry.Rid);
            entries.Clear();
        }
    }
    public RenderTextureEntry GetRenderTexture(int id) => _renderTextures.GetOrAdd(id, _ => new Lazy<RenderTextureEntry>(() => new RenderTextureEntry())).Value;

    //the host waits for the answers to these, also if something fails
    public void Handle(SetRenderTextureFormat command)
    {
        try
        {
            var entry = GetRenderTexture(command.assetId);
            entry.SetSize(command.size.x, command.size.y);
            entry.Flags = EnumHelpers.Convert(command.filterMode, command.wrapU, command.wrapV) | TextureFlags.FlipV | (entry.Flags & (TextureFlags.FlipU | TextureFlags.RightEye));
            entry.InvokeFlagsChanged();
        }
        finally
        {
            RendererManager.Instance.BackgroundMessagingManager.SendCommand(new RenderTextureResult { assetId = command.assetId, instanceChanged = true });
        }
    }
    public void Handle(UnloadRenderTexture command)
    {
        if (_renderTextures.TryRemove(command.assetId, out var entry)) entry.Value.Free();
    }

    public readonly VideoManager Videos = new();
    public readonly DesktopManager Desktops = new();

    //uploads and materials use these on different threads
    public ConcurrentDictionary<int, TextureEntry> Texture2Ds = new();
    public ConcurrentDictionary<int, TextureEntry> Texture3Ds = new();
    public ConcurrentDictionary<int, TextureEntry> Cubemaps = new();

    /// <summary>
    /// Finds the texture of a material property, whose id also contains the type of the texture
    /// </summary>
    public TextureEntry Get(int packedId)
    {
        if (packedId == -1) return null; //ids of videos and desktops are negative too
        IdPacker<TextureAssetType>.Unpack(packedId, out var id, out var type);
        return type switch
        {
            TextureAssetType.Texture2D => Texture2Ds.GetValueOrDefault(id),
            TextureAssetType.Texture3D => Texture3Ds.GetValueOrDefault(id),
            TextureAssetType.Cubemap => Cubemaps.GetValueOrDefault(id),
            TextureAssetType.RenderTexture => GetRenderTexture(id),
            TextureAssetType.VideoTexture => Videos.Get(id),
            TextureAssetType.Desktop => Desktops.Get(id),
            _ => null,
        };
    }

    private TextureEntry GetOrCreate(int index)
    {
        if (!Texture2Ds.TryGetValue(index, out var entry))
        {
            entry = new TextureEntry
            {
                Rid = SafeCalls.CreateTexture(Image.CreateEmpty(4,4,false,Image.Format.Rgb8)),
            };
            Texture2Ds[index] = entry;
        }
        return entry;
    }
    public void Handle(SetTexture2DFormat command)
    {
        var instanceChanged = false;
        try
        {
            var entry = GetOrCreate(command.assetId);
            entry.Width = command.width;
            entry.Height = command.height;
            entry.MipmapCount = command.mipmapCount;
            entry.Format = command.format;
            entry.Flags = (entry.Flags & ~TextureFlags.Profile) | EnumHelpers.Convert(command.format, command.profile);
            entry.InvokeFlagsChanged();
            instanceChanged = entry.Instantiated;
            entry.Instantiated = true;
            //TODO: this should clear the image
        }
        finally
        {
            var result = new SetTexture2DResult
            {
                assetId = command.assetId,
                type = TextureUpdateResultType.FormatSet,
                instanceChanged = instanceChanged,
            };
            RendererManager.Instance.BackgroundMessagingManager.SendCommand(result);
        }
    }
    public void Handle(SetTexture2DProperties command)
    {
        try
        {
            var entry = GetOrCreate(command.assetId);
            entry.Flags = (entry.Flags & TextureFlags.Profile) | EnumHelpers.Convert(command.filterMode, command.wrapU, command.wrapV);
            entry.InvokeFlagsChanged();
        }
        finally
        {
            var result = new SetTexture2DResult
            {
                assetId = command.assetId,
                type = TextureUpdateResultType.PropertiesSet,
                instanceChanged = false,
            };
            RendererManager.Instance.BackgroundMessagingManager.SendCommand(result);
        }
    }
    public void Handle(SetTexture2DData command)
    {
        try
        {
            var entry = GetOrCreate(command.assetId);
            //TODO: is this data somehow mangled for unity, and we need to somehow unmangle it
            var size = ImageHelpers.GetDstImageSize(entry.Width, entry.Height, entry.Format.ToGodotAll(), out _, 0);
            var slice = SharedMemoryAccessor.Instance.AccessSlice(command.data);
            Image image;
            entry.Uploads++;
            if (slice.RawData.Length >= size)
            {
                var data = slice.RawData[..size];
                image = ImageHelpers.Create(entry.Width, entry.Height, false, entry.Format, data);
                //if (true) image.SavePng($"user://testImage{command.assetId}.{entry.Width}x{entry.Height}.{entry.Format}.png");
            }
            else
            {
                entry.IncompleteUploads++;
                //TODO: figure out why invalid data is being sent
                //is frooxengine sending smaller mipmaps?
                //GD.Print($"Format: {entry.Format} Size: {entry.Width}x{entry.Height} Expected: {size} Actual: {slice.RawData.Length}");
                image = Image.CreateEmpty(entry.Width, entry.Height, false, Image.Format.Dxt1);
            }

            var tempRid = SafeCalls.CreateTexture(image);
            RenderingServer.TextureReplace(entry.Rid, tempRid);
            RenderingServer.FreeRid(tempRid);
        }
        finally
        {
            var result = new SetTexture2DResult
            {
                assetId = command.assetId,
                type = TextureUpdateResultType.DataUpload,
                instanceChanged = false,
            };
            RendererManager.Instance.BackgroundMessagingManager.SendCommand(result);
        }
    }
    public void Handle(UnloadTexture2D command)
    {
        if (Texture2Ds.TryRemove(command.assetId, out var value)) RenderingServer.FreeRid(value.Rid);
    }

    public static Rid CreateCubemap(IEnumerable<Image> faces) =>
        SafeCalls.CreateCubemap(new global::Godot.Collections.Array<Image>(faces));
    public static Rid CreateTexture3D(IReadOnlyList<Image> slices) =>
        SafeCalls.CreateTexture3D(slices[0].GetFormat(), slices[0].GetWidth(), slices[0].GetHeight(), new global::Godot.Collections.Array<Image>(slices));

    //materials keep using the entry's rid, so it exists before the data arrives
    public static TextureEntry CreateCubemapEntry() =>
        new() { Rid = CreateCubemap(Enumerable.Range(0, 6).Select(_ => Image.CreateEmpty(4, 4, false, Image.Format.Rgb8))) };
    public static TextureEntry CreateTexture3DEntry() =>
        new() { Rid = CreateTexture3D([Image.CreateEmpty(4, 4, false, Image.Format.Rgb8)]) };

    public static void Replace(TextureEntry entry, Rid newTexture)
    {
        RenderingServer.TextureReplace(entry.Rid, newTexture);
        RenderingServer.FreeRid(newTexture);
    }

    private static TextureEntry GetOrCreate(ConcurrentDictionary<int, TextureEntry> entries, int index, Func<TextureEntry> create)
    {
        if (!entries.TryGetValue(index, out var entry)) entries[index] = entry = create();
        return entry;
    }
    private static void Unload(ConcurrentDictionary<int, TextureEntry> entries, int index)
    {
        if (entries.TryRemove(index, out var entry)) RenderingServer.FreeRid(entry.Rid);
    }
    private static bool SetFormat(TextureEntry entry, int width, int height, int depth, int mipmapCount, TextureFormat format, ColorProfile profile)
    {
        entry.Width = width;
        entry.Height = height;
        entry.Depth = depth;
        entry.MipmapCount = mipmapCount;
        entry.Format = format;
        entry.Flags = (entry.Flags & ~TextureFlags.Profile) | EnumHelpers.Convert(format, profile);
        entry.InvokeFlagsChanged();

        var instanceChanged = entry.Instantiated;
        entry.Instantiated = true;
        return instanceChanged;
    }

    public void Handle(SetCubemapFormat command)
    {
        var instanceChanged = false;
        try
        {
            instanceChanged = SetFormat(GetOrCreate(Cubemaps, command.assetId, CreateCubemapEntry), command.size, command.size, 6, command.mipmapCount, command.format, command.profile);
            Cubemaps[command.assetId].CubemapLevels.Clear();
        }
        finally
        {
            SendCubemapResult(command.assetId, TextureUpdateResultType.FormatSet, instanceChanged);
        }
    }
    public void Handle(SetCubemapProperties command)
    {
        try
        {
            var entry = GetOrCreate(Cubemaps, command.assetId, CreateCubemapEntry);
            entry.Flags = (entry.Flags & TextureFlags.Profile) | EnumHelpers.Convert(command.filterMode, TextureWrapMode.Clamp, TextureWrapMode.Clamp);
            entry.InvokeFlagsChanged();
        }
        finally
        {
            SendCubemapResult(command.assetId, TextureUpdateResultType.PropertiesSet);
        }
    }
    public void Handle(SetCubemapData command)
    {
        try
        {
            var entry = GetOrCreate(Cubemaps, command.assetId, CreateCubemapEntry);
            if (entry.Format.Supported())
            {
                ReadCubemapLevels(entry, SharedMemoryAccessor.Instance.AccessSlice(command.data).RawData, command);
                if (entry.CubemapLevels.TryGetValue(0, out var largest))
                {
                    //godot needs all of them or none. reflection probes use them for rough surfaces
                    var count = System.Numerics.BitOperations.Log2((uint)entry.Width) + 1;
                    var levels = Enumerable.Range(0, count).Select(i => entry.CubemapLevels.GetValueOrDefault(i)).ToArray();
                    if (levels.Contains(null)) levels = [largest];
                    else entry.CubemapLevels.Clear();
                    Replace(entry, CreateCubemap(Enumerable.Range(0, 6).Select(face =>
                        ImageHelpers.Create(entry.Width, entry.Height, levels.Length > 1, entry.Format, levels.SelectMany(i => i[face]).ToArray())).ToList()));
                    entry.Uploads++;
                }
            }
        }
        finally
        {
            SendCubemapResult(command.assetId, TextureUpdateResultType.DataUpload);
        }
    }
    //the host sends the smaller levels of large cubemaps first, and each larger one separately
    private static void ReadCubemapLevels(TextureEntry entry, ReadOnlySpan<byte> data, SetCubemapData command)
    {
        for (var i = 0; i < command.mipStarts[0].Count; i++)
        {
            var level = command.startMipLevel + i;
            var size = ImageHelpers.GetDstImageSize(Mathf.Max(entry.Width >> level, 1), Mathf.Max(entry.Height >> level, 1), entry.Format.ToGodotAll(), out _, 0);
            var faces = new byte[6][];
            for (var face = 0; face < 6; face++)
            {
                //the starts are in pixels
                var start = MathHelper.PixelsToBytes(command.mipStarts[face][i], entry.Format);
                if (start + size > data.Length)
                {
                    GD.PushWarning($"Cubemap {command.assetId} has too little data (level {level}, {entry.Width} {entry.Format}, {data.Length} bytes)");
                    return;
                }
                faces[face] = data.Slice(start, size).ToArray();
            }
            entry.CubemapLevels[level] = faces;
        }
    }
    public void Handle(UnloadCubemap command) => Unload(Cubemaps, command.assetId);
    private static void SendCubemapResult(int assetId, TextureUpdateResultType type, bool instanceChanged = false) =>
        RendererManager.Instance.BackgroundMessagingManager.SendCommand(new SetCubemapResult { assetId = assetId, type = type, instanceChanged = instanceChanged });

    public void Handle(SetTexture3DFormat command)
    {
        var instanceChanged = false;
        try
        {
            instanceChanged = SetFormat(GetOrCreate(Texture3Ds, command.assetId, CreateTexture3DEntry), command.width, command.height, command.depth, command.mipmapCount, command.format, command.profile);
        }
        finally
        {
            SendTexture3DResult(command.assetId, TextureUpdateResultType.FormatSet, instanceChanged);
        }
    }
    public void Handle(SetTexture3DProperties command)
    {
        try
        {
            var entry = GetOrCreate(Texture3Ds, command.assetId, CreateTexture3DEntry);
            entry.Flags = (entry.Flags & TextureFlags.Profile) | EnumHelpers.Convert(command.filterMode, command.wrapU, command.wrapV);
            entry.InvokeFlagsChanged();
        }
        finally
        {
            SendTexture3DResult(command.assetId, TextureUpdateResultType.PropertiesSet);
        }
    }
    public void Handle(SetTexture3DData command)
    {
        try
        {
            var entry = GetOrCreate(Texture3Ds, command.assetId, CreateTexture3DEntry);
            if (entry.Format.Supported() && entry.Depth > 0)
            {
                var data = SharedMemoryAccessor.Instance.AccessSlice(command.data).RawData;
                var size = ImageHelpers.GetDstImageSize(entry.Width, entry.Height, entry.Format.ToGodotAll(), out _, 0);
                if (data.Length >= size * entry.Depth)
                {
                    var slices = new List<Image>();
                    for (var slice = 0; slice < entry.Depth; slice++) slices.Add(ImageHelpers.Create(entry.Width, entry.Height, false, entry.Format, data.Slice(slice * size, size)));
                    Replace(entry, CreateTexture3D(slices));
                }
                else GD.PushWarning($"3D texture {command.assetId} has too little data ({entry.Width}x{entry.Height}x{entry.Depth} {entry.Format}, {data.Length} bytes)");
            }
        }
        finally
        {
            SendTexture3DResult(command.assetId, TextureUpdateResultType.DataUpload);
        }
    }
    public void Handle(UnloadTexture3D command) => Unload(Texture3Ds, command.assetId);
    private static void SendTexture3DResult(int assetId, TextureUpdateResultType type, bool instanceChanged = false) =>
        RendererManager.Instance.BackgroundMessagingManager.SendCommand(new SetTexture3DResult { assetId = assetId, type = type, instanceChanged = instanceChanged });
}
