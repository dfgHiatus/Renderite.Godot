using Godot;

namespace Renderite.Godot.Source;

/// <summary>
/// Puts the active render space's skybox material (RenderSpaceUpdate.skyboxMaterialAssetId) on the WorldEnvironment's sky.
/// Unity can use any material. Here only the ones made for it (ProceduralSkybox, GradientSkybox) and those that have a second version in
/// Resources/SkyShaders work, anything else (or no skybox) falls back to the scene's default sky material
/// </summary>
public static class SkyboxManager
{
    private static Rid _sky;
    private static Rid _defaultMaterial;
    private static bool _initialized;
    private static Rid _currentMaterial;
    private static int _warnedMaterial = int.MinValue;
    private static MaterialInstance _acquired;

    private static bool Initialize()
    {
        if (_initialized) return true;
        var environment = Main.Instance?.GetNodeOrNull<WorldEnvironment>("WorldEnvironment")?.Environment;
        if (environment?.Sky is null) return false;
        _sky = environment.Sky.GetRid();
        _defaultMaterial = environment.Sky.SkyMaterial?.GetRid() ?? new Rid();
        _currentMaterial = _defaultMaterial;
        _initialized = true;
        return true;
    }

    /// <summary>
    /// Only for closing: the sky must not use a material that's freed
    /// </summary>
    public static void Reset()
    {
        if (_initialized) RenderingServer.SkySetMaterial(_sky, _defaultMaterial);
        _initialized = false;
        _acquired = null;
    }

    /// <summary>
    /// Has to be called before a material is freed
    /// </summary>
    public static void Remove(MaterialInstance material)
    {
        if (!_initialized || _acquired != material && _currentMaterial != material.MaterialRid) return;
        RenderingServer.SkySetMaterial(_sky, _defaultMaterial);
        _currentMaterial = _defaultMaterial;
        _acquired = null;
    }

    public static void Apply(int materialAssetId)
    {
        //the renderers have their new materials by now, and the sky gets its new one below
        MaterialInstance.FreeUnloaded();
        if (!Initialize()) return;

        var material = _defaultMaterial;
        MaterialInstance acquired = null;
        if (materialAssetId >= 0 &&
            RendererManager.Instance.AssetManager.MaterialManager.Materials.TryGetValue(materialAssetId, out var instance) &&
            instance.Shader is { BaseShader: not null } shader)
        {
            //the shader can still change, so this is checked every frame
            if (shader.IsSky) material = instance.MaterialRid;
            else if (shader.HasSkyVersion)
            {
                acquired = instance;
                material = _acquired == instance ? _currentMaterial : instance.AcquireSky();
            }
            else if (_warnedMaterial != materialAssetId)
            {
                _warnedMaterial = materialAssetId;
                GD.Print($"Skybox material {materialAssetId} uses {shader.Name}, which doesn't work as a sky yet. Using the default one");
            }
        }

        if (material == _currentMaterial) return;
        _currentMaterial = material;
        RenderingServer.SkySetMaterial(_sky, material);
        _acquired?.ReleaseSky(); //after the sky stopped using it
        _acquired = acquired;
    }
}
