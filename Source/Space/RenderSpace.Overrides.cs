using System.Collections.Generic;
using System.Linq;
using Renderite.Godot.Source.Scene;
using Renderite.Godot.Source.SharedMemory;
using Renderite.Shared;

namespace Renderite.Godot.Source;

public partial class RenderSpace
{
    private SceneInstanceList<TransformOverrideInstance> _transformOverrides;
    private SceneInstanceList<MaterialOverrideInstance> _materialOverrides;

    private void InitializeOverrides()
    {
        _transformOverrides = new SceneInstanceList<TransformOverrideInstance>(this);
        _materialOverrides = new SceneInstanceList<MaterialOverrideInstance>(this);
    }
    private void CleanupOverrides()
    {
        _transformOverrides.CleanupAll();
        _materialOverrides.CleanupAll();
    }

    private void HandleOverridesUpdate(RenderSpaceUpdate data)
    {
        if (data.renderTransformOverridesUpdate is { } transforms)
        {
            _transformOverrides.HandleAdditionRemoval(transforms);
            if (!transforms.states.IsEmpty)
            {
                var ids = transforms.skinnedMeshRenderersIndexes.IsEmpty ? [] : SharedMemoryAccessor.Instance.AccessData(transforms.skinnedMeshRenderersIndexes);
                var index = 0;
                foreach (var state in SharedMemoryAccessor.Instance.AccessData(transforms.states))
                {
                    if (state.renderableIndex < 0) break;
                    List<SkinnedMeshInstance> meshes = null;
                    if (state.skinnedMeshRendererCount >= 0) //otherwise they are the same as before
                    {
                        meshes = [];
                        for (var i = 0; i < state.skinnedMeshRendererCount; i++) meshes.Add(SkinnedMeshes.ElementAtOrDefault(ids[index++]));
                    }
                    _transformOverrides[state.renderableIndex].UpdateState(state, meshes);
                }
            }
        }
        if (data.renderMaterialOverridesUpdate is { } materials)
        {
            _materialOverrides.HandleAdditionRemoval(materials);
            if (materials.states.IsEmpty) return;
            var overrides = materials.materialOverrideStates.IsEmpty ? [] : SharedMemoryAccessor.Instance.AccessData(materials.materialOverrideStates);
            var index = 0;
            foreach (var state in SharedMemoryAccessor.Instance.AccessData(materials.states))
            {
                if (state.renderableIndex < 0) break;
                _materialOverrides[state.renderableIndex].UpdateState(state.context, GetMeshRenderer(state.packedMeshRendererIndex),
                    overrides.Slice(index, state.materrialOverrideCount).ToArray());
                index += state.materrialOverrideCount;
            }
        }
    }
}
