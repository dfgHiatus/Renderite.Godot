using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Renderite.Godot.Source.Cameras;
using Renderite.Godot.Source.Helpers;
using Renderite.Shared;
using Environment = Godot.Environment;

namespace Renderite.Godot.Source.Scene;

/// <summary>
/// A camera that draws to a render texture. The main camera is in HeadOutputManager
/// </summary>
//TODO: shadows of directional lights can't be disabled for a camera
public class CameraInstance : SceneInstance, ILodCamera
{
    //layer mask bits of selective cameras, see TransformNode.LayerMask
    private const uint SelectiveMasks = ~(TransformNode.ScreenMask | TransformNode.ProbeCameraMask);
    private static uint _usedMasks;

    private Rid _camera;
    private RenderTextureEntry _texture;
    private CameraState _state;
    private uint _mask;
    private uint _exclusion;
    private bool _transparent;
    private readonly List<FilterBackdrop> _backdrops = [];
    private TransformNode[] _selective = [];
    private TransformNode[] _excluded = [];
    private Environment _environment;

    protected override void OnInitialize() => _camera = RenderingServer.CameraCreate();

    public void UpdateState(CameraState state, TransformNode[] selective, TransformNode[] excluded)
    {
        _state = state;
        SetSelective(selective, excluded);

        var texture = state.renderTextureAssetId < 0 ? null : RendererManager.Instance.AssetManager.TextureManager.GetRenderTexture(state.renderTextureAssetId);
        if (texture != _texture)
        {
            _texture?.Detach(_camera);
            _texture = texture;
        }
        UpdateBackground();
        InstanceValid = true;
        UpdateTransform();
        MotionBlur.Set(_camera, state.postprocessing && state.motionBlur && texture is not null, Scale);
        _transparent = state.clearMode is not CameraClearMode.Skybox && !HasOpaqueBackground;
        _texture?.SetFlipU(false);
        _texture?.Attach(_camera, IsDrawing, GetTarget());
        UpdateCullMask();
        UpdateReflections();
    }

    private CameraTarget GetTarget()
    {
        var rect = _state.viewport;
        //unity's starts at the bottom
        var visible = new Rect2(rect.x, 1f - rect.y - rect.height, rect.width, rect.height).Intersection(CameraTarget.All);
        var background = _state.clearMode is CameraClearMode.Color && _transparent ? _state.backgroundColor.ToLinearBackground() : default;
        return new CameraTarget(_transparent, visible.HasArea() ? visible : CameraTarget.All, _state.depth,
            _state.clearMode is CameraClearMode.Depth or CameraClearMode.Nothing, background, _state.renderShadows, _state.postprocessing);
    }
    private bool IsDrawing => _state.enabled && _texture is not null && Base.IsVisibleInTree();
    private uint CullMask => _mask != 0 ? _mask : TransformNode.DefaultMask | (_state.renderPrivateUI ? TransformNode.PrivateMask : 0);
    private void UpdateCullMask()
    {
        ViewContexts.Set(_camera, RenderingContext.Camera, CullMask, IsDrawing, _exclusion);
        AmbientOcclusion.Set(_camera, Occlusion);
    }
    private float Occlusion => _state.postprocessing && IsDrawing ? AmbientOcclusion.CameraIntensity : 0f;
    private void UpdateReflections() => ScreenReflections.Set(_camera, IsDrawing && _state is { postprocessing: true, screenSpaceReflections: true, forwardOnly: false, projection: not CameraProjection.Orthographic });

    private uint _lodMask;
    uint ILodCamera.LodMask
    {
        get => _mask != 0 ? _mask : _lodMask; //selective cameras already have a bit of their own
        set => ViewContexts.SetLodMask(_camera, _lodMask = value);
    }
    LodView? ILodCamera.LodView
    {
        get
        {
            if (!IsDrawing) return null;
            var orthographic = _state.projection is CameraProjection.Orthographic;
            var halfHeight = orthographic ? _state.orthographicSize * Scale : Mathf.Tan(Mathf.DegToRad(Mathf.Clamp(_state.fieldOfView, 1f, 179f)) * 0.5f);
            return new LodView(Base.GlobalPosition, halfHeight, orthographic, ViewContexts.GetCullMask(_camera));
        }
    }

    /// <summary>
    /// Makes a backdrop for each filter this camera sees (see FilterBackdrop)
    /// </summary>
    public IReadOnlyList<FilterBackdrop> UpdateBackdrops()
    {
        //only cameras with their own bit, and more filters behind each other are rare
        const int limit = 4;
        var filters = _mask == 0 || !IsDrawing
            ? []
            : MeshInstance.Filters.Where(i => (i.Base.LayerMask & _mask) != 0 && i.InstanceValid && i.Base.IsVisibleInTree())
                .GroupBy(i => i.SortingOrder).OrderBy(i => i.Key).Take(limit).ToArray();
        while (_backdrops.Count > filters.Length)
        {
            var last = _backdrops[^1];
            _backdrops.RemoveAt(_backdrops.Count - 1);
            ReturnMask(last.Mask);
            last.Free();
        }
        while (_backdrops.Count < filters.Length)
        {
            if (TakeMask() is not (not 0 and var mask)) break;
            _backdrops.Add(new FilterBackdrop(mask));
        }
        var size = _texture?.GetSize(_camera) ?? default;
        for (var i = 0; i < _backdrops.Count; i++)
        {
            var parent = i + 1 < _backdrops.Count ? _backdrops[i + 1].Viewport : _texture.GetViewport(_camera);
            _backdrops[i].Set(filters[i].ToArray(), _mask, parent, size.X, size.Y, _transparent, _environment?.GetRid() ?? new Rid());
            AmbientOcclusion.Set(_backdrops[i].Camera, Occlusion);
            SetView(_backdrops[i].Camera);
        }
        return _backdrops;
    }
    /// <summary>
    /// Reserves a bit of the layer mask, or returns 0 if there's none left
    /// </summary>
    public static uint TakeMask()
    {
        var free = SelectiveMasks & ~_usedMasks;
        var mask = free & (~free + 1); //lowest bit
        _usedMasks |= mask;
        return mask;
    }
    public static void ReturnMask(uint mask) => _usedMasks &= ~mask;

    private Vector2I TextureSize => new(_texture.Width, _texture.Height);
    private bool HasOpaqueBackground => _state.clearMode is CameraClearMode.Color && _state.backgroundColor.w >= 1f;
    /// <summary>
    /// For cameras without a skybox: nothing in the background, but the light still comes from the sky, like in unity
    /// </summary>
    public static Environment CreateEnvironment() => new()
    {
        Sky = Main.Instance.GetNodeOrNull<WorldEnvironment>("WorldEnvironment")?.Environment?.Sky,
        AmbientLightSource = Environment.AmbientSource.Sky,
        ReflectedLightSource = Environment.ReflectionSource.Sky,
        BackgroundMode = Environment.BGMode.ClearColor,
    };
    private void UpdateBackground()
    {
        if (_state.clearMode is CameraClearMode.Skybox)
        {
            RenderingServer.CameraSetEnvironment(_camera, _state.postprocessing && _texture is not null ? PostProcessing.GetSky(TextureSize) : new Rid());
            return;
        }
        if (_environment is null)
        {
            _environment = CreateEnvironment();
        }
        _environment.BackgroundMode = HasOpaqueBackground ? Environment.BGMode.Color : Environment.BGMode.ClearColor;
        _environment.BackgroundColor = _state.backgroundColor.ToGodotColor();
        _environment.GlowEnabled = false;
        if (_state.postprocessing && _texture is not null) PostProcessing.SetBloom(_environment, TextureSize);
        RenderingServer.CameraSetEnvironment(_camera, _environment.GetRid());
    }

    private void SetSelective(TransformNode[] selective, TransformNode[] excluded)
    {
        if (selective.SequenceEqual(_selective) && excluded.SequenceEqual(_excluded)) return;
        foreach (var node in _selective.Concat(_excluded))
            if (GodotObject.IsInstanceValid(node))
            {
                if (_mask != 0) node.SetCameraMask(_mask, null);
                if (_exclusion != 0) node.ExcludeFrom(_exclusion, false);
            }
        _selective = selective;
        _excluded = excluded;

        ReturnMask(_exclusion);
        _exclusion = 0;
        if (selective.Length == 0)
        {
            FreeMask();
            if (excluded.Length == 0) return;
            _exclusion = TakeMask();
            if (_exclusion == 0) GD.PushWarning("Too many cameras that don't draw some objects, this one draws everything");
            else
                foreach (var node in excluded) node?.ExcludeFrom(_exclusion, true);
        }
        else if (_mask == 0)
        {
            _mask = TakeMask();
            if (_mask == 0) GD.PushWarning("Too many cameras that only draw some objects, this one draws everything");
        }
        if (_mask == 0) return;
        foreach (var node in selective) node?.SetCameraMask(_mask, true);
        foreach (var node in excluded) node?.SetCameraMask(_mask, false);
    }
    private void FreeMask()
    {
        ReturnMask(_mask);
        _mask = 0;
    }

    protected override void UpdateTransform() => SetView(_camera);
    private float Scale
    {
        get
        {
            var scale = _state.useTransformScale ? Base.GlobalBasis.Scale.Abs().Dot(Vector3.One) / 3f : 1f;
            return float.IsNaN(scale) ? 1e-5f : Mathf.Clamp(scale, 1e-5f, 1e6f);
        }
    }
    private void SetView(Rid camera)
    {
        var transform = Base.GlobalTransform;
        var scale = Scale;
        var near = Mathf.Clamp(_state.nearClip * scale, 1e-4f, 1e6f);
        var far = Mathf.Clamp(_state.farClip * scale, near + 1e-4f, 1e6f);
        //TODO: panoramic
        if (_state.projection is CameraProjection.Orthographic)
            RenderingServer.CameraSetOrthogonal(camera, Mathf.Clamp(_state.orthographicSize * scale, 1e-6f, 1e6f) * 2f, near, far);
        else RenderingServer.CameraSetPerspective(camera, Mathf.Clamp(_state.fieldOfView, 1f, 179f), near, far);

        //unity's cameras look along +Z
        if (transform.Basis.Determinant() == 0) return;
        RenderingServer.CameraSetTransform(camera, transform.Orthonormalized() * new Transform3D(new Basis(Vector3.Up, Mathf.Pi), Vector3.Zero));
    }

    protected override void OnVisibilityChanged()
    {
        if (!InstanceValid) return;
        _texture?.SetEnabled(_camera, IsDrawing);
        UpdateCullMask();
        UpdateReflections();
    }

    public override void Cleanup()
    {
        LodCameras.Release(this);
        _texture?.Detach(_camera);
        _texture = null;
        SetSelective([], []);
        UpdateBackdrops();
        base.Cleanup();
        MotionBlur.Remove(_camera);
        ScreenReflections.Set(_camera, false);
        ViewContexts.Remove(_camera);
        RenderingServer.FreeRid(_camera);
        _environment = null;
    }
}
