using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using Renderite.Godot.Source.Cameras;
using Renderite.Godot.Source.Helpers;
using Renderite.Godot.Source.SharedMemory;
using Renderite.Godot.Source.Splats;
using Renderite.Shared;
using Array = Godot.Collections.Array;

namespace Renderite.Godot.Source;

public class AssetManager
{
    public class AssetContainer
    {
        public Dictionary<int, Rid> Dictionary = new();
        private Func<Rid> _createFunc;

        public AssetContainer(Func<Rid> create)
        {
            _createFunc = create;
        }
        public Rid Get(int index)
        {
            if (Dictionary.TryGetValue(index, out var result)) return result;
            result = _createFunc();
            Dictionary[index] = result;
            return result;
        }
        public void Unload(int index)
        {
            if (Dictionary.TryGetValue(index, out var rid)) RenderingServer.FreeRid(rid);
            Dictionary.Remove(index);
        }
    }

    public MaterialManager MaterialManager = new();
    //renderers can use one before it's uploaded, on different threads
    public ConcurrentDictionary<int, MeshAsset> Meshes = new();
    public TextureManager TextureManager = new();
    public RenderBufferManager RenderBuffers = new();

    /// <summary>
    /// Frees everything. Only for closing, after everything in the scene is gone and when no command is handled anymore. Godot can crash
    /// if it has to do this itself
    /// </summary>
    public void FreeAll()
    {
        MeshAsset.ApplyUploads();
        MaterialInstance.FreeUnloaded();
        foreach (var material in MaterialManager.Materials.Values) material.Cleanup();
        MaterialManager.Materials.Clear();
        foreach (var mesh in Meshes.Values) mesh.Free();
        Meshes.Clear();
        TextureManager.FreeAll();
    }

    public MeshAsset GetMesh(int index)
    {
        if (index < 0) return null;
        return Meshes.GetOrAdd(index, _ => MeshAsset.Create());
    }

    private readonly ConcurrentDictionary<int, GaussianSplatAsset> _gaussianSplats = new();
    public GaussianSplatAsset GetGaussianSplat(int index) => index < 0 ? null : _gaussianSplats.GetOrAdd(index, _ => new GaussianSplatAsset());

    public void HandleRenderCommand(RendererCommand command)
    {
        if (command is ShaderUpload or SetTexture2DData or SetCubemapData or SetTexture3DData) QaMode.CountUpload();
        switch (command)
        {
            //TODO: does frooxengine properly ensure that referenced objects are unreferenced before sending unload commands, or do we need to do so ourselves?
            case RendererShutdown:
                {
                    Main.Instance.GetTree().Quit(); //todo: do we need to do more than this?
                    return;
                }
            case PostProcessingConfig postProcessingConfig:
                {
                    PostProcessing.Handle(postProcessingConfig);
                    PackerMemoryPool.Instance.Return(postProcessingConfig);
                    break;
                }
            case QualityConfig qualityConfig:
                {
                    RenderQuality.Handle(qualityConfig);
                    PackerMemoryPool.Instance.Return(qualityConfig);
                    break;
                }
            case MeshUploadData meshUploadData:
                {
                    var index = meshUploadData.assetId;
                    try
                    {
                        GetMesh(index).Upload(meshUploadData);
                    }
                    finally //the host waits for the answer
                    {
                        RendererManager.Instance.BackgroundMessagingManager.SendCommand(new MeshUploadResult
                        {
                            assetId = index,
                            instanceChanged = true,
                        });

                        PackerMemoryPool.Instance.Return(meshUploadData);
                    }
                    break;
                }
            case MeshUnload meshUnload:
                {
                    var index = meshUnload.assetId;
                    if (Meshes.TryRemove(index, out var mesh)) mesh.Cleanup();
                    PackerMemoryPool.Instance.Return(meshUnload);
                    break;
                }
            case GaussianSplatUpload gaussianSplatUpload:
                {
                    QaMode.CountUpload();
                    var changed = GetGaussianSplat(gaussianSplatUpload.assetId).Upload(gaussianSplatUpload);
                    RendererManager.Instance.BackgroundMessagingManager.SendCommand(new GaussianSplatResult { assetId = gaussianSplatUpload.assetId, instanceChanged = changed });
                    if (gaussianSplatUpload is GaussianSplatUploadRaw raw) PackerMemoryPool.Instance.Return(raw);
                    if (gaussianSplatUpload is GaussianSplatUploadEncoded encoded) PackerMemoryPool.Instance.Return(encoded);
                    break;
                }
            case UnloadGaussianSplat unloadGaussianSplat:
                {
                    if (_gaussianSplats.TryRemove(unloadGaussianSplat.assetId, out var splat)) splat.Unload();
                    PackerMemoryPool.Instance.Return(unloadGaussianSplat);
                    break;
                }
            case GaussianSplatConfig gaussianSplatConfig:
                {
                    //only limits how much unity sorts per frame, see SplatSorter
                    PackerMemoryPool.Instance.Return(gaussianSplatConfig);
                    break;
                }
            case ShaderUpload shaderUpload:
                {
                    MaterialManager.Handle(shaderUpload);
                    PackerMemoryPool.Instance.Return(shaderUpload);
                    break;
                }
            case ShaderUnload shaderUnload:
                {
                    MaterialManager.Handle(shaderUnload);
                    PackerMemoryPool.Instance.Return(shaderUnload);
                    break;
                }
            case UnloadMaterial unloadMaterial:
                {
                    MaterialManager.Handle(unloadMaterial);
                    PackerMemoryPool.Instance.Return(unloadMaterial);
                    break;
                }
            case UnloadMaterialPropertyBlock unloadMaterialPropertyBlock:
                {
                    MaterialManager.Handle(unloadMaterialPropertyBlock);
                    PackerMemoryPool.Instance.Return(unloadMaterialPropertyBlock);
                    break;
                }
            case MaterialPropertyIdRequest materialPropertyIdRequest:
                {
                    MaterialManager.Handle(materialPropertyIdRequest);
                    PackerMemoryPool.Instance.Return(materialPropertyIdRequest);
                    break;
                }
            case MaterialsUpdateBatch materialsUpdateBatch:
                {
                    MaterialManager.Handle(materialsUpdateBatch);
                    //PackerMemoryPool.Instance.Return(materialsUpdateBatch);
                    break;
                }
            case SetTexture2DFormat setTexture2DFormat:
                {
                    TextureManager.Handle(setTexture2DFormat);
                    PackerMemoryPool.Instance.Return(setTexture2DFormat);
                    break;
                }
            case SetTexture2DProperties setTexture2DProperties:
                {
                    TextureManager.Handle(setTexture2DProperties);
                    PackerMemoryPool.Instance.Return(setTexture2DProperties);
                    break;
                }
            case SetTexture2DData setTexture2DData:
                {
                    TextureManager.Handle(setTexture2DData);
                    PackerMemoryPool.Instance.Return(setTexture2DData);
                    break;
                }
            case UnloadTexture2D unloadTexture2D:
                {
                    TextureManager.Handle(unloadTexture2D);
                    PackerMemoryPool.Instance.Return(unloadTexture2D);
                    break;
                }
            case SetRenderTextureFormat setRenderTextureFormat:
                {
                    TextureManager.Handle(setRenderTextureFormat);
                    PackerMemoryPool.Instance.Return(setRenderTextureFormat);
                    break;
                }
            case UnloadRenderTexture unloadRenderTexture:
                {
                    TextureManager.Handle(unloadRenderTexture);
                    PackerMemoryPool.Instance.Return(unloadRenderTexture);
                    break;
                }
            case SetCubemapFormat setCubemapFormat:
                {
                    TextureManager.Handle(setCubemapFormat);
                    PackerMemoryPool.Instance.Return(setCubemapFormat);
                    break;
                }
            case SetCubemapProperties setCubemapProperties:
                {
                    TextureManager.Handle(setCubemapProperties);
                    PackerMemoryPool.Instance.Return(setCubemapProperties);
                    break;
                }
            case SetCubemapData setCubemapData:
                {
                    TextureManager.Handle(setCubemapData);
                    PackerMemoryPool.Instance.Return(setCubemapData);
                    break;
                }
            case UnloadCubemap unloadCubemap:
                {
                    TextureManager.Handle(unloadCubemap);
                    PackerMemoryPool.Instance.Return(unloadCubemap);
                    break;
                }
            case SetTexture3DFormat setTexture3DFormat:
                {
                    TextureManager.Handle(setTexture3DFormat);
                    PackerMemoryPool.Instance.Return(setTexture3DFormat);
                    break;
                }
            case SetTexture3DProperties setTexture3DProperties:
                {
                    TextureManager.Handle(setTexture3DProperties);
                    PackerMemoryPool.Instance.Return(setTexture3DProperties);
                    break;
                }
            case SetTexture3DData setTexture3DData:
                {
                    TextureManager.Handle(setTexture3DData);
                    PackerMemoryPool.Instance.Return(setTexture3DData);
                    break;
                }
            case UnloadTexture3D unloadTexture3D:
                {
                    TextureManager.Handle(unloadTexture3D);
                    PackerMemoryPool.Instance.Return(unloadTexture3D);
                    break;
                }
            case VideoTextureLoad videoTextureLoad:
                {
                    TextureManager.Videos.Handle(videoTextureLoad);
                    PackerMemoryPool.Instance.Return(videoTextureLoad);
                    break;
                }
            case VideoTextureUpdate videoTextureUpdate:
                {
                    TextureManager.Videos.Handle(videoTextureUpdate);
                    PackerMemoryPool.Instance.Return(videoTextureUpdate);
                    break;
                }
            case VideoTextureProperties videoTextureProperties:
                {
                    TextureManager.Videos.Handle(videoTextureProperties);
                    PackerMemoryPool.Instance.Return(videoTextureProperties);
                    break;
                }
            case VideoTextureStartAudioTrack videoTextureStartAudioTrack:
                {
                    TextureManager.Videos.Handle(videoTextureStartAudioTrack);
                    PackerMemoryPool.Instance.Return(videoTextureStartAudioTrack);
                    break;
                }
            case UnloadVideoTexture unloadVideoTexture:
                {
                    TextureManager.Videos.Handle(unloadVideoTexture);
                    PackerMemoryPool.Instance.Return(unloadVideoTexture);
                    break;
                }
            case SetDesktopTextureProperties setDesktopTextureProperties:
                {
                    TextureManager.Desktops.Handle(setDesktopTextureProperties);
                    PackerMemoryPool.Instance.Return(setDesktopTextureProperties);
                    break;
                }
            case UnloadDesktopTexture unloadDesktopTexture:
                {
                    TextureManager.Desktops.Handle(unloadDesktopTexture);
                    PackerMemoryPool.Instance.Return(unloadDesktopTexture);
                    break;
                }
            default:
                RenderBuffers.Handle(command);
                break;
        }
    }
}
