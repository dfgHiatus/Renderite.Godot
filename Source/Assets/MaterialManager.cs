using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Godot;
using Renderite.Godot.Source.SharedMemory;
using Renderite.Shared;
using FileAccess = System.IO.FileAccess;

namespace Renderite.Godot.Source;

public class MaterialManager
{
    public const int 
        SrcBlendProperty = 0,
        DstBlendProperty = 1,
        ZTestProperty = 2,
        OffsetFactorProperty = 3,
        OffsetUnitsProperty = 4,
        CullProperty = 5,
        ZWriteProperty = 6,
        StencilProperty = 7,
        StencilCompProperty = 8,
        StencilOpProperty = 9,
        ColorMaskProperty = 10,
        SrcBlendBaseProperty = 11,
        DstBlendBaseProperty = 12,
        StencilReadMaskProperty = 13,
        StencilWriteMaskProperty = 14
        ;
    public static readonly List<StringName> PropertyIdMap = 
    [
        "_SrcBlend",
        "_DstBlend",
        "_ZTest",
        "_OffsetFactor",
        "_OffsetUnits",
        "_Cull",
        "_ZWrite", //previously this broke text because ShaderInstance didn't put a newline after the ZWRITE_MODE define
        "_Stencil",
        "_StencilComp",
        "_StencilOp",
        "_ColorMask",
        "_SrcBlendBase", //XSToon2.0's names for _SrcBlend and _DstBlend
        "_DstBlendBase",
        "_StencilReadMask",
        "_StencilWriteMask",
    ];

    public Dictionary<string, ShaderInstance> Shaders = new();
    public Dictionary<int, ShaderInstance> ShaderMap = new();
    //written on a messaging thread, read on the main thread
    public readonly ConcurrentDictionary<int, MaterialInstance> Materials = new();
    public readonly ConcurrentDictionary<int, PropertyBlock> PropertyBlocks = new();
    
    private static string ShaderPath(string shaderName) => $"res://Resources/Shaders/{shaderName}.gdshader";

    /// <summary>
    /// Splits "Name KEYWORD1 KEYWORD2" (the unity source file name, then the enabled keywords) into the shader name and its
    /// keywords. Unity file names can contain spaces ("XSToon2.0 Cutout", "FurFX 3.0 Shell 10Layer"), so the longest
    /// leading run of tokens that names an existing shader wins, otherwise the first token is the name
    /// </summary>
    private static (string name, string[] keywords) ResolveShaderName(string file)
    {
        var tokens = file.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var count = tokens.Length; count > 1; count--)
        {
            var candidate = string.Join(' ', tokens.Take(count));
            if (ResourceLoader.Exists(ShaderPath(candidate))) return (candidate, tokens.Skip(count).ToArray());
        }
        return (tokens.FirstOrDefault() ?? "", tokens.Skip(1).ToArray());
    }

    public void Handle(ShaderUpload command)
    {
        try
        {
            Load(command);
        }
        finally //the host waits for the answer, also if the shader can't be loaded
        {
            RendererManager.Instance.BackgroundMessagingManager.SendCommand(new ShaderUploadResult
            {
                assetId = command.assetId,
                instanceChanged = true,
            });
        }
    }
    private void Load(ShaderUpload command)
    {
        //with the mod it's already the name and keywords
        var file = command.file;
        if (ShaderIdentity.IsFile(file))
        {
            var start = Time.GetTicksUsec();
            file = ShaderIdentity.Resolve(file, out var warning);
            if (QaMode.Enabled) GD.Print($"Shader file {command.file.GetFile()} is {file}, {(Time.GetTicksUsec() - start) / 1000.0:0.00} ms");
            if (warning is not null) GD.PushWarning(warning);
        }
        var (shaderName, variants) = ResolveShaderName(file);
        var path = ShaderPath(shaderName);

        if (Shaders.TryGetValue(file, out var s)) ShaderMap[command.assetId] = s;
        else
        {
            var shader = new ShaderInstance
            {
                Name = file,
                MeshVariant = ShaderInstance.MeshVariants.GetValueOrDefault(shaderName),
            };
            if (ResourceLoader.Exists(path))
            {
                //GD.Print($"Loading {path} with keywords {(variants.Length > 0 ? string.Join(" ", variants) : "none")}");
                var baseShader = ResourceLoader.Load<Shader>(path);
                var baseCode = new StringBuilder();
                foreach (var keyword in variants) baseCode.Append($"#define {keyword}\n");
                baseCode.Append(baseShader.Code);
                shader.IsFilter = baseShader.Code.Contains("res://Resources/ShaderIncs/Filters/");
                shader.CastsShadows = !shader.IsFilter && ShaderInstance.GetCastsShadows(shaderName, baseShader.Code);
                shader.BaseShader = baseCode.ToString();
            }
            else GD.Print($"Unimplemented: {shaderName}");
            Shaders[file] = shader;
            ShaderMap[command.assetId] = shader;
        }
    }
    public void Handle(UnloadMaterial command)
    {
        if (Materials.TryRemove(command.assetId, out var material)) material.Unload();
    }
    public void Handle(UnloadMaterialPropertyBlock command)
    {
        if (PropertyBlocks.TryRemove(command.assetId, out var block)) block.Cleanup();
    }
    public void Handle(ShaderUnload command)
    {
        ShaderMap.Remove(command.assetId);
    }

    public void Handle(MaterialPropertyIdRequest request)
    {
        var command = new MaterialPropertyIdResult { requestId = request.requestId, };
        foreach (var name in request.propertyNames)
        {
            var index = PropertyIdMap.IndexOf(name);
            if (index >= 0) command.propertyIDs.Add(index);
            else
            {
                command.propertyIDs.Add(PropertyIdMap.Count);
                //GD.Print($"Index {PropertyIdMap.Count}: {name}");
                PropertyIdMap.Add(name);
            }
        }
        RendererManager.Instance.BackgroundMessagingManager.SendCommand(command);
    }

    public void Handle(MaterialsUpdateBatch command)
    {
        try
        {
            Apply(command);
        }
        finally //the host doesn't update these materials again before it has the answer, and expects exactly one
        {
            RendererManager.Instance.BackgroundMessagingManager.SendCommand(new MaterialsUpdateBatchResult { updateBatchId = command.updateBatchId });
        }
    }
    private void Apply(MaterialsUpdateBatch command)
    {
        var instanceChangedBuffer = new BitSpan(SharedMemoryAccessor.Instance.AccessData(command.instanceChangedBuffer));
        var reader = new MaterialUpdateReader(command, instanceChangedBuffer);
        MaterialInstance materialTarget = null;
        PropertyBlock blockTarget = null;
        var isMaterialPropertyBlock = false;
        var updateCount = 0;
        bool? instanceChanged = null;
        
        try
        {
            while (reader.HasNextUpdate)
            {
                //TODO: WriteInstanceChanged scares me, i dont know if stuff will break if i don't update it properly
                var update = reader.ReadUpdate();
                if (update.updateType is MaterialPropertyUpdateType.SelectTarget)
                {
                    if (updateCount == command.materialUpdateCount) isMaterialPropertyBlock = true;
                    updateCount++;
                    materialTarget?.EndUpdate();
                    materialTarget = null;
                    if (instanceChanged.HasValue) reader.WriteInstanceChanged(instanceChanged.Value);
                    instanceChanged = false;
                    if (isMaterialPropertyBlock)
                    {
                        if (!PropertyBlocks.TryGetValue(update.propertyID, out blockTarget))
                        {
                            PropertyBlocks[update.propertyID] = blockTarget = new PropertyBlock();
                            instanceChanged = true;
                        }
                    }
                    else
                    {
                        if (!Materials.TryGetValue(update.propertyID, out var mat))
                        {
                            mat = new MaterialInstance();
                            Materials[update.propertyID] = mat;
                            instanceChanged = true;
                        }
                        materialTarget = mat;
                        materialTarget.BeginUpdate();
                    }
                }
                else if (isMaterialPropertyBlock)
                {
                    var name = PropertyIdMap[update.propertyID];
                    switch (update.updateType)
                    {
                        case MaterialPropertyUpdateType.SetFloat:
                            blockTarget.SetValue(name, reader.ReadFloat());
                            break;
                        case MaterialPropertyUpdateType.SetFloat4:
                            blockTarget.SetValue(name, reader.ReadVector());
                            break;
                        case MaterialPropertyUpdateType.SetFloat4x4:
                            blockTarget.SetValue(name, reader.ReadMatrix());
                            break;
                        case MaterialPropertyUpdateType.SetFloatArray:
                            blockTarget.SetValue(name, reader.AccessFloatArray().ToArray());
                            break;
                        case MaterialPropertyUpdateType.SetFloat4Array:
                            blockTarget.SetValue(name, reader.AccessVectorArray().ToArray());
                            break;
                        case MaterialPropertyUpdateType.SetTexture:
                            var texture = reader.ReadInt();
                            blockTarget.TextureIds[update.propertyID] = texture;
                            blockTarget.SetTexture(update.propertyID, RendererManager.Instance.AssetManager.TextureManager.Get(texture));
                            break;
                    }
                }
                else
                {
                    if (materialTarget is null)
                    {
                        //GD.Print("Material Target is empty!");
                        continue;
                    }
                    if (update.updateType != MaterialPropertyUpdateType.SetShader && !materialTarget.Instantiated) throw new Exception();
                    var propertyId = update.propertyID;
                    switch (update.updateType)
                    {
                        case MaterialPropertyUpdateType.SetShader:
                        {
                            materialTarget.Shader = ShaderMap.GetValueOrDefault(propertyId);
                            if (!materialTarget.Instantiated)
                            {
                                instanceChanged = true;
                                materialTarget.Instantiated = true;
                            }
                            break;
                        }
                        case MaterialPropertyUpdateType.SetRenderQueue:
                            ApplyRenderQueue(materialTarget, propertyId);
                            break;
                        case MaterialPropertyUpdateType.SetInstancing:
                        {
                            //not used?
                            break;
                        }
                        case MaterialPropertyUpdateType.SetRenderType:
                        {
                            var renderType = (MaterialRenderType)propertyId;
                            materialTarget.UseBlendMode = true;
                            materialTarget.Type = renderType;
                            break;
                        }
                        case MaterialPropertyUpdateType.SetFloat:
                        {
                            ApplyFloat(materialTarget, propertyId, reader.ReadFloat());
                            break;
                        }
                        case MaterialPropertyUpdateType.SetFloat4:
                        {
                            materialTarget.SetValue(PropertyIdMap[propertyId], reader.ReadVector());
                            break;
                        }
                        case MaterialPropertyUpdateType.SetFloat4x4:
                        {
                            materialTarget.SetValue(PropertyIdMap[propertyId], reader.ReadMatrix());
                            break;
                        }
                        case MaterialPropertyUpdateType.SetFloatArray:
                        {
                            materialTarget.SetValue(PropertyIdMap[propertyId], reader.AccessFloatArray().ToArray());
                            break;
                        }
                        case MaterialPropertyUpdateType.SetFloat4Array:
                        {
                            materialTarget.SetValue(PropertyIdMap[propertyId], reader.AccessVectorArray().ToArray());
                            break;
                        }
                        case MaterialPropertyUpdateType.SetTexture:
                        {
                            var texture = reader.ReadInt();
                            materialTarget.TextureIds[propertyId] = texture;
                            materialTarget.SetTexture(propertyId, RendererManager.Instance.AssetManager.TextureManager.Get(texture));
                            break;
                        }
                    }
                    /*
                    bool? nullable3 = nullable1;
                    //nullable1 = this.HandleMaterialUpdate(ref reader, ref update, target1) ? new bool?(true) : nullable3;
                    */
                }
            }
        }
        finally
        {
            //first, because EndUpdate can throw and the host reads this either way
            if (instanceChanged.HasValue) reader.WriteInstanceChanged(instanceChanged.Value);
            materialTarget?.EndUpdate();
        }
    }

    /// <summary>
    /// Applies unity's render queue. Stencil effects depend on draw order, so it's mapped onto godot's render priority, relative
    /// to the geometry (2000) or transparent (3000) queue. godot sorts opaque and transparent separately
    /// </summary>
    public static void ApplyRenderQueue(MaterialInstance materialTarget, int queue)
    {
        var relative = queue >= 2500 ? queue - 3000 : queue - 2000;
        materialTarget.RenderPriority = Mathf.Clamp(relative, -128, 127);
        materialTarget.RenderQueue = queue;
    }

    /// <summary>
    /// Applies a float property, which is either a render state (blending, culling, stencil...) or a shader uniform
    /// </summary>
    public static void ApplyFloat(MaterialInstance materialTarget, int propertyId, float value)
    {
        switch (propertyId)
        {
            //_SrcBlend
            case SrcBlendProperty:
            case SrcBlendBaseProperty:
            {
                materialTarget.UseBlendMode = true;
                materialTarget.SourceBlendProp = value;
                break;
            }
            //_DstBlend
            case DstBlendProperty:
            case DstBlendBaseProperty:
            {
                materialTarget.UseBlendMode = true;
                materialTarget.DestinationBlendProp = value;
                break;
            }
            //_ZTest
            case ZTestProperty:
            {
                /*
                   Less,
                   Greater,
                   LessOrEqual,
                   GreaterOrEqual,
                   Equal,
                   NotEqual,
                   Always,
                 */
                //TODO: godot has 3 ztest modes, either it's default, which does what you expect, inverted, which draws behind other objects, and disabled, which always draws
                //Less and LessOrEqual are essentially the same, and can map to default
                //Greater and GreaterOrEqual can map to inverted
                //NotEqual and Always can convert to Disabled
                //what the fuck do i map equal to
                var mode = 0;
                var asInt = (int)value;
                mode = asInt switch
                {
                    1 => 1,
                    3 => 1,
                    5 => 2,
                    6 => 2,
                    _ => 0,
                };
                switch (mode)
                {
                    case 0:
                        materialTarget.ChangeBaseShader(ShaderVariant.ZTestDefault, ShaderVariant.ZTestMask);
                        break;
                    case 1:
                        materialTarget.ChangeBaseShader(ShaderVariant.ZTestInvert, ShaderVariant.ZTestMask);
                        break;
                    case 2:
                        materialTarget.ChangeBaseShader(ShaderVariant.ZTestDisable, ShaderVariant.ZTestMask);
                        break;
                }
                break;
            }
            case OffsetFactorProperty:
            {
                materialTarget.UpdateDepthOffset(value, null);
                materialTarget.SetValue(PropertyIdMap[propertyId], value);
                break;
            }
            case OffsetUnitsProperty:
            {
                materialTarget.UpdateDepthOffset(null, value);
                materialTarget.SetValue(PropertyIdMap[propertyId], value);
                break;
            }
            case CullProperty:
            {
                var asInt = (int)value;
                var variantValue = asInt switch
                {
                    1 => ShaderVariant.CullModeFront,
                    2 => ShaderVariant.CullModeBack,
                    _ => ShaderVariant.CullModeOff,
                };
                materialTarget.ChangeBaseShader(variantValue, ShaderVariant.CullModeMask);
                break;
            }
            case ZWriteProperty:
            {
                var asInt = (int)value;
                var variantValue = asInt == 0 ? ShaderVariant.ZWriteOff : ShaderVariant.ZWriteOn;
                materialTarget.ChangeBaseShader(variantValue, ShaderVariant.ZWriteMask);
                break;
            }
            case StencilProperty:
                materialTarget.StencilRef = (int)value;
                break;
            case StencilCompProperty:
                materialTarget.StencilComp = (int)value;
                break;
            case StencilOpProperty:
                materialTarget.StencilOp = (int)value;
                break;
            case StencilReadMaskProperty:
                materialTarget.StencilReadMask = (int)value;
                break;
            case StencilWriteMaskProperty:
                materialTarget.StencilWriteMask = (int)value;
                break;
            case ColorMaskProperty:
                materialTarget.ColorMask = (int)value;
                break;
            default:
            {
                materialTarget.SetValue(PropertyIdMap[propertyId], value);
                break;
            }
        }
    }
}
