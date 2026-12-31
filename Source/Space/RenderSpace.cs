using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Godot.NativeInterop;
using Renderite.Godot.Source.Cameras;
using Renderite.Godot.Source.Helpers;
using Renderite.Godot.Source.Scene;
using Renderite.Godot.Source.SharedMemory;
using Renderite.Shared;

namespace Renderite.Godot.Source;

public partial class RenderSpace : Node3D
{
    public int Id;
    public bool IsActive;
    public bool IsOverlay;
    public Vector3 RootPosition;
    public Quaternion RootRotation;
    public Vector3 RootScale;
    public bool OverridePosition;
    public bool ViewPositionIsExternal;
    public Vector3 OverridenPosition;
    public Quaternion OverridenRotation;
    public Vector3 OverridenScale;
    public int SkyboxMaterialId = -1;
    public RenderSH2 AmbientLight;
    public readonly List<TransformNode> Nodes = [];
    public readonly SceneInstanceList<MeshInstance> Meshes;
    public readonly SceneInstanceList<SkinnedMeshInstance> SkinnedMeshes;
    public readonly SceneInstanceList<LightInstance> Lights;
    public readonly SceneInstanceList<LayerInstance> Layers;
    public readonly SceneInstanceList<CameraInstance> Cameras;
    public readonly SceneInstanceList<LodGroupInstance> LodGroups;
    public readonly SceneInstanceList<GaussianSplatInstance> GaussianSplats;
    public readonly SceneInstanceList<CameraPortalInstance> CameraPortals;
    private bool _lastPrivate;
    private bool _lastActive;
    public Transform3D RootTransform => TransformHelpers.TransformFromTRS(RootPosition, RootRotation, RootScale);

    public RenderSpace()
    {
        Meshes = new SceneInstanceList<MeshInstance>(this);
        SkinnedMeshes = new SceneInstanceList<SkinnedMeshInstance>(this);
        Lights = new SceneInstanceList<LightInstance>(this);
        Layers = new SceneInstanceList<LayerInstance>(this);
        Cameras = new SceneInstanceList<CameraInstance>(this);
        InitializeRenderBuffers();
        LodGroups = new SceneInstanceList<LodGroupInstance>(this);
        GaussianSplats = new SceneInstanceList<GaussianSplatInstance>(this);
        CameraPortals = new SceneInstanceList<CameraPortalInstance>(this);
        InitializeProbes();
        InitializeOverrides();
    }

    /// <summary>
    /// Frees everything in the scene that isn't a node
    /// </summary>
    public void Cleanup()
    {
        Cameras.CleanupAll();
        LodGroups.CleanupAll();
        GaussianSplats.CleanupAll();
        CameraPortals.CleanupAll();
        CleanupProbes();
        CleanupOverrides();
        _displays?.CleanupAll();
        Meshes.CleanupAll();
        SkinnedMeshes.CleanupAll();
        Lights.CleanupAll();
        Layers.CleanupAll();
        CleanupRenderBuffers();
    }

    public void UpdateOverlayPositioning(Transform3D referenceTransform)
    {
        if (IsOverlay)
        {
            //Transform = referenceNode.GlobalTransform * TransformHelpers.TransformFromTR(-RootPosition, RootRotation);
            Transform = referenceTransform * RootTransform.AffineInverse();
            //TODO: is this correct?
            /*
            transform.position = referenceTransform.position - this.RootPosition;
            transform.rotation = referenceTransform.rotation * this.RootRotation;
            transform.localScale = referenceTransform.localScale;
            */
        }
    }

    public void HandleUpdate(RenderSpaceUpdate data)
    {
        IsActive = data.isActive;
        IsOverlay = data.isOverlay;

        if (IsActive != _lastActive)
        {
            _lastActive = IsActive;
            Visible = IsActive;
        }

        if (data.isPrivate != _lastPrivate)
        {
            _lastPrivate = data.isPrivate;
            foreach (var node in Nodes) node.IsPrivate = _lastPrivate;
        }

        RootPosition = data.rootTransform.position.ToGodot();
        RootRotation = data.rootTransform.rotation.ToGodot();
        RootScale = data.rootTransform.scale.ToGodotLiteral(); //we don't want to convert (1,1,1) to (-1,1,1)

        OverridePosition = data.overrideViewPosition;
        ViewPositionIsExternal = data.viewPositionIsExternal;
        SkyboxMaterialId = data.skyboxMaterialAssetId;
        AmbientLight = data.ambientLight;
        OverridenPosition = data.overridenViewTransform.position.ToGodot();
        OverridenRotation = data.overridenViewTransform.rotation.ToGodot();
        OverridenScale = data.overridenViewTransform.scale.ToGodotLiteral();

        if (data.transformsUpdate is not null) HandleTransformUpdate(data.transformsUpdate);
        if (data.meshRenderersUpdate is not null) HandleMeshRenderablesUpdate(data.meshRenderersUpdate);
        if (data.skinnedMeshRenderersUpdate is not null) HandleSkinnedMeshRenderablesUpdate(data.skinnedMeshRenderersUpdate);
        if (data.lightsUpdate is not null) HandleLightsUpdate(data.lightsUpdate);
        if (data.camerasUpdate is not null) HandleCamerasUpdate(data.camerasUpdate);
        if (data.cameraPortalsUpdate is not null) HandleCameraPortalsUpdate(data.cameraPortalsUpdate);
        if (data.layersUpdate is not null) HandleLayersUpdate(data.layersUpdate);
        HandleRenderBuffersUpdate(data);
        HandleProbesUpdate(data);
        //last, because it needs the current renderers
        if (data.lodGroupUpdate is not null) HandleLodGroupsUpdate(data.lodGroupUpdate);
        if (data.gaussianSplatRenderersUpdate is not null) HandleGaussianSplatsUpdate(data.gaussianSplatRenderersUpdate);
        HandleOverridesUpdate(data);
        HandleDisplaysUpdate(data.blitToDisplaysUpdate);
    }

    private void HandleTransformUpdate(TransformsUpdate update)
    {
        if (!update.removals.IsEmpty)
        {
            var removals = SharedMemoryAccessor.Instance.AccessData(update.removals);
            foreach (var remove in removals)
            {
                if (remove < 0) break;
                if (remove >= Nodes.Count) continue;
                var toRemove = Nodes[remove];
                foreach (var c in toRemove.GetChildren()) toRemove.RemoveChild(c);
                toRemove.QueueFree();
                Nodes[remove] = Nodes.Last();
                Nodes.RemoveAt(Nodes.Count - 1);
            }
        }
        while (Nodes.Count < update.targetTransformCount)
        {
            var node = new TransformNode { IsPrivate = _lastPrivate };
            AddChild(node);
            Nodes.Add(node);
        }
        if (!update.parentUpdates.IsEmpty)
        {
            var parentUpdates = SharedMemoryAccessor.Instance.AccessData(update.parentUpdates);
            // i just want to mention i compressed around 25-30 loc down to this
            foreach (var parentUpdate in parentUpdates)
            {
                if (parentUpdate.transformId < 0) break;
                var node = Nodes[parentUpdate.transformId];

                var parent = node.GetParent();
                if (parent is not null)
                    parent.RemoveChild(node);
                Nodes[parentUpdate.newParentId].AddChild(node);
                node.InvokeParentChanged();
            }
            //
        }
        if (!update.poseUpdates.IsEmpty)
        {
            var poseUpdates = SharedMemoryAccessor.Instance.AccessData(update.poseUpdates);
            foreach (var poseUpdate in poseUpdates)
            {
                if (poseUpdate.transformId < 0) break;
                var node = Nodes[poseUpdate.transformId];
                node.SetPose(poseUpdate.pose);
            }
        }
    }

    private void HandleCamerasUpdate(CameraRenderablesUpdate update)
    {
        Cameras.HandleAdditionRemoval(update);
        if (update.states.IsEmpty) return;
        var states = SharedMemoryAccessor.Instance.AccessData(update.states);
        var ids = update.transformIds.IsEmpty ? [] : SharedMemoryAccessor.Instance.AccessData(update.transformIds).ToArray();
        var index = 0;
        foreach (var state in states)
        {
            if (state.renderableIndex < 0) break;
            var selective = ids.Skip(index).Take(state.selectiveRenderCount).Select(i => Nodes.ElementAtOrDefault(i)).ToArray();
            index += state.selectiveRenderCount;
            var excluded = ids.Skip(index).Take(state.excludeRenderCount).Select(i => Nodes.ElementAtOrDefault(i)).ToArray();
            index += state.excludeRenderCount;
            Cameras[state.renderableIndex].UpdateState(state, selective, excluded);
        }
    }

    private void HandleCameraPortalsUpdate(CameraPortalsRenderablesUpdate update)
    {
        CameraPortals.HandleAdditionRemoval(update);
        if (update.states.IsEmpty) return;
        foreach (var state in SharedMemoryAccessor.Instance.AccessData(update.states))
        {
            if (state.renderableIndex < 0) break;
            CameraPortals[state.renderableIndex].UpdateState(state, Meshes.ElementAtOrDefault(state.meshRendererIndex));
        }
    }

    private void HandleLayersUpdate(LayerUpdate update)
    {
        Layers.HandleAdditionRemoval(update);
        if (update.layerAssignments.IsEmpty) return;
        //one for each added layer
        var assignments = SharedMemoryAccessor.Instance.AccessData(update.layerAssignments);
        var index = 0;
        foreach (var layer in Layers)
            if (layer.Type is null && index < assignments.Length) layer.SetLayer(assignments[index++]);
    }

    /// <summary>
    /// Moves everything on the overlay layer in front of the camera. Has to be called after every update, which can move it back
    /// </summary>
    public void UpdateOverlayLayers(Transform3D transform, bool visible)
    {
        foreach (var layer in Layers)
        {
            if (layer.Type is not LayerType.Overlay) continue;
            if (layer.Base.Visible != visible) layer.Base.Visible = visible;
            if (visible && layer.Base.GlobalTransform != transform) layer.Base.GlobalTransform = transform;
        }
    }

    private void HandleLightsUpdate(LightRenderablesUpdate update)
    {
        Lights.HandleAdditionRemoval(update);
        if (update.states.IsEmpty) return;
        var states = SharedMemoryAccessor.Instance.AccessData(update.states);
        foreach (var state in states)
        {
            if (state.renderableIndex < 0) break;
            var light = Lights[state.renderableIndex];
            light.SetType(state.type.ToGodot());
            light.Brightness = state.color.ToGodotColor().Luminance * state.intensity;
            light.SetColor(state.color.ToGodotColor(), state.intensity, state.range, state.spotAngle);
            light.SetShadow(state.shadowType, state.shadowStrength, state.shadowBias, state.shadowNormalBias);
        }
    }

    private void HandleSkinnedMeshRenderablesUpdate(SkinnedMeshRenderablesUpdate update)
    {
        SkinnedMeshes.HandleAdditionRemoval(update);
        HandleMeshRenderablesUpdateBase(update, SkinnedMeshes);
        if (!update.boundsUpdates.IsEmpty)
        {
            foreach (var boundsUpdate in SharedMemoryAccessor.Instance.AccessData(update.boundsUpdates))
            {
                if (boundsUpdate.renderableIndex < 0) break;
                SkinnedMeshes[boundsUpdate.renderableIndex].SetBounds(boundsUpdate.localBounds.ToGodot());
            }
        }
        if (!update.boneAssignments.IsEmpty)
        {
            var boneAssignments = SharedMemoryAccessor.Instance.AccessData(update.boneAssignments);
            var boneIndices = SharedMemoryAccessor.Instance.AccessData(update.boneTransformIndexes);
            var boneIndex = 0;
            foreach (var boneAssignment in boneAssignments)
            {
                if (boneAssignment.renderableIndex < 0) break;
                var mesh = SkinnedMeshes[boneAssignment.renderableIndex];

                var bones = new int[boneAssignment.boneCount];
                for (var i = 0; i < bones.Length; i++) bones[i] = boneIndices[boneIndex++];

                if (mesh.TrackedBones is not null) foreach (var bone in mesh.TrackedBones) bone.Cleanup();
                mesh.TrackedBones = bones.Select((bone, index) => new SkinnedMeshInstance.Bone(Nodes.ElementAtOrDefault(bone), index, mesh)).ToArray();
                mesh.UpdateAllTransforms();
                mesh.SetRootBone(boneAssignment.rootBoneTransformId < 0 ? null : Nodes.ElementAtOrDefault(boneAssignment.rootBoneTransformId));
            }
        }
        if (!update.realtimeBoundsUpdates.IsEmpty)
        {
            var toSpace = GlobalTransform.AffineInverse();
            foreach (ref var request in SharedMemoryAccessor.Instance.AccessData(update.realtimeBoundsUpdates))
            {
                if (request.renderableIndex < 0) break;
                var mesh = SkinnedMeshes[request.renderableIndex];
                //it's left invalid if the mesh isn't loaded yet
                if (mesh.ComputeGlobalBounds() is not { } bounds) continue;
                request.computedGlobalBounds = (toSpace * bounds).ToRenderite();
                mesh.SetGlobalBounds(bounds);
            }
        }
        if (!update.blendshapeUpdateBatches.IsEmpty)
        {
            var blendshapeUpdateBatches = SharedMemoryAccessor.Instance.AccessData(update.blendshapeUpdateBatches);
            var blendshapeUpdates = SharedMemoryAccessor.Instance.AccessData(update.blendshapeUpdates);
            var updateIndex = 0;
            foreach (var blendshapeUpdateBatch in blendshapeUpdateBatches)
            {
                if (blendshapeUpdateBatch.renderableIndex < 0) break;
                var mesh = SkinnedMeshes[blendshapeUpdateBatch.renderableIndex];
                for (var i = 0; i < blendshapeUpdateBatch.blendshapeUpdateCount; i++)
                {
                    var blend = blendshapeUpdates[updateIndex++];
                    mesh.BlendShapeValues[blend.blendshapeIndex] = blend.weight;
                }
                mesh.UpdateBlendShapes();
            }
        }
    }

    private void HandleMeshRenderablesUpdate(MeshRenderablesUpdate update)
    {
        Meshes.HandleAdditionRemoval(update);
        HandleMeshRenderablesUpdateBase(update, Meshes);
    }
    private void HandleMeshRenderablesUpdateBase<T>(MeshRenderablesUpdate update, List<T> list) where T : MeshInstance
    {
        if (update.meshStates.IsEmpty) return;
        var meshStates = SharedMemoryAccessor.Instance.AccessData(update.meshStates);
        var materials = SharedMemoryAccessor.Instance.AccessData(update.meshMaterialsAndPropertyBlocks);
        var materialsIndex = 0;
        foreach (var meshState in meshStates)
        {
            if (meshState.renderableIndex < 0) break;
            var mesh = list[meshState.renderableIndex];
            var changed = mesh.SetSortingOrder(meshState.sortingOrder, IsOverlay);
            mesh.ShadowCasting = meshState.shadowCastMode.ToGodot();
            //MotionVectorGenerationMode is ignored, seems unity specific
            if (meshState.materialCount >= 0)
            {
                var matArray = new MaterialInstance[meshState.materialCount];
                for (var i = 0; i < meshState.materialCount; i++)
                {
                    var matId = materials[materialsIndex++];
                    var mat = RendererManager.Instance.AssetManager.MaterialManager.Materials.GetValueOrDefault(matId);
                    matArray[i] = mat;
                }
                mesh.Materials = matArray;
                if (meshState.materialPropertyBlockCount >= 0)
                {
                    var blocks = new PropertyBlock[meshState.materialPropertyBlockCount];
                    for (var i = 0; i < blocks.Length; i++)
                        blocks[i] = RendererManager.Instance.AssetManager.MaterialManager.PropertyBlocks.GetValueOrDefault(materials[materialsIndex++]);
                    mesh.PropertyBlocks = blocks;
                }
                changed = true;
            }
            var asset = RendererManager.Instance.AssetManager.GetMesh(meshState.meshAssetId);
            if (mesh.Mesh != asset) mesh.Mesh = asset; //also updates the materials
            else if (changed) mesh.UpdateMaterials();
        }
    }
}
