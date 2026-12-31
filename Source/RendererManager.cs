using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Renderite.Godot.Source.Cameras;
using Renderite.Godot.Source.Helpers;
using Renderite.Godot.Source.Scene;
using Renderite.Godot.Source.Splats;
using Renderite.Godot.Source.Startup;
using Renderite.Shared;
using Renderite.Godot.Source.SharedMemory;
using Cloudtoid.Interprocess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

namespace Renderite.Godot.Source;

public partial class RendererManager : Node
{
    public static RendererManager Instance;

    private Bootstrapper _bootstrapper;
    private bool _bootstrapped;

    public SharedMemoryAccessor SharedMemory { get; private set; }
    public MessagingManager PrimaryMessagingManager;
    public MessagingManager BackgroundMessagingManager;

    public Dictionary<int, RenderSpace> Spaces = new();
    public AssetManager AssetManager = new();
    private RendererInitData _initData;
    private bool _initReceived;
    private bool _initFinalized;

    private readonly FrameStartData _frameStartData = new FrameStartData
    {
        performance = new PerformanceState()
    };

    public int LastFrameIndex { get; private set; } = -1;
    private volatile FrameSubmitData _frameData;
    private readonly AutoResetEvent _frameReceived = new(false);

    public override void _Ready()
    {
        base._Ready();
        Instance = this;
        //godot would close with the window, while the host still saves worlds and settings
        GetTree().AutoAcceptQuit = false;
        RenderingServer.FramePreDraw += OnFramePreDraw;
        //the button of addons/close_resonite in the editor
        if (EngineDebugger.IsActive())
            EngineDebugger.RegisterMessageCapture("renderite", Callable.From((string message, global::Godot.Collections.Array _) =>
            {
                if (message != "close") return false;
                Close();
                return true;
            }));
        var args = OS.GetCmdlineArgs();

        GD.Print("Starting...");
        _bootstrapper = new Bootstrapper(() =>
        {
            GD.Print("Quitting because the Resonite process quit.");
            GetTree().CallDeferred("quit");
        });

        string resonitePath = null;
        string dotnetExecutable = null;
        var launchResonite = true;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i].ToLower();
            if (arg.Contains("resonitepath"))
            {
                var next = args[i + 1];
                i++;
                resonitePath = next;
            }
            else if (arg.Contains("executable"))
            {
                var next = args[i + 1];
                i++;
                dotnetExecutable = next;
            }
            else if (arg == QaMode.Argument)
            {
                AddChild(new QaMode(args[++i]));
            }
            else if (arg == Vr.FakeHeadset.Argument && QaMode.Enabled)
            {
                AddChild(new Vr.FakeHeadset(args[++i]));
            }
            else if (arg.Contains("noautolaunch"))
            {
                launchResonite = false;
            }
        }

        resonitePath = ResoniteInstall.Find(resonitePath);
        AssetManager.TextureManager.Videos.ResonitePath = resonitePath ?? "";
        if (!launchResonite)
        {
            GD.Print(
                $"Resonite auto launch disabled, please run Renderite.Host.dll manually with -shmprefix {_bootstrapper.ShmPrefix}");
            return;
        }

        var resoniteArgs = args.SkipWhile(arg => arg.ToLower() != "--resoniteargs").Skip(1).ToArray();
        void Launch(string path)
        {
            ResoniteInstall.Check(path);
            var (executable, hostArgs) = ResoniteInstall.GetHostCommand(path, dotnetExecutable);
            _bootstrapper.LaunchResonite(path, executable, hostArgs, ResoniteInstall.AddModLoader(path, resoniteArgs));
        }
        if (resonitePath is not null) Launch(resonitePath);
        else
            ResoniteInstall.Ask(path =>
            {
                if (path is null) GetTree().CallDeferred("quit");
                else
                {
                    AssetManager.TextureManager.Videos.ResonitePath = path;
                    Launch(path);
                }
            });
    }

    public override void _Notification(int what)
    {
        if (what == NotificationWMCloseRequest) Close();
    }
    private void Close()
    {
        //like in unity: the host saves and then sends RendererShutdown. asked a second time, it closes without waiting for unfinished saves and uploads
        if (_initFinalized) RequestShutdown();
        else GetTree().Quit();
    }

    public override void _ExitTree()
    {
        base._ExitTree();
        RenderingServer.FramePreDraw -= OnFramePreDraw;
        if (EngineDebugger.HasCapture("renderite")) EngineDebugger.UnregisterMessageCapture("renderite");
        _bootstrapper?.Stop();

        //the messaging threads run until the process ends. a command that waits for the rendering server when godot closes would
        //wait forever, and godot for it. so let the current ones finish, which needs this thread, and ignore the rest
        _closing = true;
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref _runningCommands) > 0 && timeout.ElapsedMilliseconds < 15000)
        {
            RenderingServer.ForceSync();
            Thread.Sleep(1);
        }
        if (_runningCommands > 0) GD.Print("A command is still running while closing");
        AssetManager.TextureManager.Videos.Stop();
        AssetManager.TextureManager.Desktops.Stop();
        //godot crashes in its own cleanup if they are left
        foreach (var space in Spaces.Values) space.Cleanup();
        Spaces.Clear();
        SplatDrawing.Free();
        ProbeRenderer.Free();
        CameraTasks.Free();
        SkyboxManager.Reset();
        AssetManager.FreeAll();
    }
    private volatile bool _closing;
    private int _runningCommands;

    public void RequestShutdown()
    {
        GD.Print("Requesting shutdown...");
        PrimaryMessagingManager.SendCommand(new RendererShutdownRequest());
    }

    public override void _Process(double delta)
    {
        base._Process(delta);

        if (!_initFinalized)
        {
            if (!_bootstrapped && _bootstrapper.TryGetQueueConnection(out var queueName, out var queueCapacity))
            {
                GD.Print($"Received queue info, connecting to {queueName} (capacity: {queueCapacity})");
                PrimaryMessagingManager = new MessagingManager(PackerMemoryPool.Instance);
                PrimaryMessagingManager.CommandHandler = HandleRenderCommand;
                PrimaryMessagingManager.FailureHandler = HandleMessagingFailure;
                PrimaryMessagingManager.WarningHandler = GD.Print;
                PrimaryMessagingManager.Connect(queueName + "Primary", isAuthority: false, queueCapacity);
                BackgroundMessagingManager = new MessagingManager(PackerMemoryPool.Instance);
                BackgroundMessagingManager.CommandHandler = HandleRenderCommand;
                BackgroundMessagingManager.FailureHandler = HandleMessagingFailure;
                BackgroundMessagingManager.WarningHandler = GD.Print;
                BackgroundMessagingManager.Connect(queueName + "Background", isAuthority: false, queueCapacity);
                GD.Print("Connected!");
                _bootstrapped = true;
            }

            return;
        }

        CameraTasks.Finish();
        _frameStartData.lastFrameIndex = LastFrameIndex;
        _frameStartData.inputs = InputManager.Instance.GetInputState();
        _frameStartData.performance.fps = (float)Performance.GetMonitor(Performance.Monitor.TimeFps);
        //TODO: other performance stats
        UpdateStreamedTextures(delta);
        lock (_renderedProbes)
        {
            _frameStartData.renderedReflectionProbes = _renderedProbes.Count > 0 ? [.. _renderedProbes] : null;
            _renderedProbes.Clear();
        }
        PrimaryMessagingManager.SendCommand(_frameStartData);

        while (_frameData == null)
        {
            if (_bootstrapper.ResoniteQuit)
                return;
            //it can still be set from an earlier frame, then this only checks once more
            _frameReceived.WaitOne(100);
        }

        //cleared first: if applying it fails it must not be applied again, removals are by index and would hit other objects then
        var frameData = _frameData;
        _frameData = null;
        try
        {
            HandleFrameUpdate(frameData);
        }
        finally
        {
            PackerMemoryPool.Instance.Return(frameData);
        }
    }

    private string _streamedTextureError;
    private void UpdateStreamedTextures(double delta)
    {
        try
        {
            AssetManager.TextureManager.Videos.Process(_frameStartData);
            AssetManager.TextureManager.Desktops.Process(_frameStartData.inputs, delta);
        }
        catch (Exception ex) //the host waits for the frame, also if a video can't be shown
        {
            if (ex.Message != _streamedTextureError) GD.PushError($"Can't update videos and desktops: {ex}");
            _streamedTextureError = ex.Message;
        }
    }

    /// <summary>
    /// Unlike in HandleFrameUpdate, every node has its final transform and has told others about it
    /// </summary>
    private void OnFramePreDraw()
    {
        if (!_initFinalized) return;
        LodGroupInstance.UpdateAll(Spaces.Values, HeadOutputManager.Instance);
        SplatDrawing.Update(Spaces.Values);
    }

    private readonly List<ReflectionProbeChangeRenderResult> _renderedProbes = [];
    /// <summary>
    /// Tells the host that a probe it asked for is done, with the next frame
    /// </summary>
    public void AddRenderedProbe(ReflectionProbeChangeRenderResult result)
    {
        lock (_renderedProbes) _renderedProbes.Add(result);
    }

    private readonly HashSet<string> _frameErrors = [];
    private void PushFrameError(string error)
    {
        if (_frameErrors.Add(error)) GD.PushError(error); //the same one can happen every frame
    }
    /// <summary>
    /// For parts of a frame: the host only sends changes, and waits forever for some answers, so the others still have to run if one fails
    /// </summary>
    private void Try(Action part)
    {
        try
        {
            part();
        }
        catch (Exception ex)
        {
            PushFrameError($"Can't apply a part of the frame: {ex}");
        }
    }

    private void HandleFrameUpdate(FrameSubmitData submitData)
    {
        LastFrameIndex = submitData.frameIndex;
        Try(() =>
        {
            MeshAsset.ApplyUploads();
            AssetManager.RenderBuffers.ApplyUploads();
            GaussianSplatAsset.FreeReplaced();
            MeshInstance.RefreshChanged();
        });

        foreach (var id in Spaces.Keys)
        {
            if (submitData.renderSpaces.Any(s => s.id == id))
                continue;

            Spaces.Remove(id, out var spaceToRemove);
            Try(() =>
            {
                spaceToRemove.Visible = false;
                spaceToRemove.Cleanup();
                spaceToRemove.QueueFree();
            });
        }

        RenderSpace activeRenderSpace = null;
        RenderSpace activeOverlayRenderSpace = null;
        foreach (var spaceData in submitData.renderSpaces)
        {
            if (!Spaces.TryGetValue(spaceData.id, out var renderSpace))
            {
                renderSpace = new RenderSpace
                {
                    Id = spaceData.id,
                };
                AddChild(renderSpace);
                Spaces.Add(spaceData.id, renderSpace);
            }

            Try(() => renderSpace.HandleUpdate(spaceData));
            if (renderSpace.IsActive && !renderSpace.IsOverlay)
            {
                if (activeRenderSpace is null) activeRenderSpace = renderSpace;
                else PushFrameError("Multiple spaces are set to active");
            }
            if (renderSpace.IsActive && renderSpace.IsOverlay)
            {
                activeOverlayRenderSpace = renderSpace;
            }
        }

        Try(() =>
        {
            //the renderers have their new materials by now, and the sky gets its new one below
            MaterialInstance.FreeUnloaded();
            if (activeRenderSpace is not null)
            {
                if (activeOverlayRenderSpace is not null)
                    activeOverlayRenderSpace.UpdateOverlayPositioning(HeadOutputManager.Instance.GetRootTransform(activeRenderSpace, submitData.vrActive));
                HeadOutputManager.Instance.Handle(submitData, activeRenderSpace);
                SkyboxManager.Apply(activeRenderSpace.SkyboxMaterialId);
                GlobalLighting.Apply(activeRenderSpace);
            }
            //like in unity there's no overlay layer in VR
            var overlayTransform = HeadOutputManager.Instance.OverlayTransform;
            foreach (var space in Spaces.Values) space.UpdateOverlayLayers(overlayTransform, !submitData.vrActive);

            RenderQuality.Update(Spaces.Values);
            ReflectionProbes.Update(Spaces.Values);
            ReflectionProbeInstance.FreeUnused();
        });
        //the host waits for probes, pictures and readbacks
        Try(ProbeRenderer.Update);
        Try(() => CameraPortalInstance.UpdateAll(Spaces.Values, HeadOutputManager.Instance));
        Try(() => CameraTasks.Start(submitData.renderTasks, Spaces));
        Try(() => TextureReadbacks.Start(submitData.readbackTasks));
        Try(() =>
        {
            BlitToDisplayInstance.UpdateAll();
            PostProcessing.UpdateMain(HeadOutputManager.Instance.Camera, Spaces.Values, HeadOutputManager.Instance.IsVRActive);
            FilterBackdrop.Update(Spaces.Values);
            ViewOverrides.Update();
            MeshInstance.RestoreMasks();
            DeformedMesh.UpdateAll();
        });

        if (submitData.outputState is not null)
            Try(() =>
            {
                HeadOutputManager.Instance.Handle(submitData.outputState, (float)GetProcessDeltaTime());
                InputManager.Instance.Handle(submitData.outputState);
            });
    }

    /// <summary>
    /// For work that uses godot on another thread, which must not happen anymore while closing
    /// </summary>
    public Task RunInBackground(Action action) => Task.Run(() =>
    {
        Interlocked.Increment(ref _runningCommands);
        try
        {
            if (!_closing) action();
        }
        catch (Exception ex)
        {
            HandleMessagingFailure(ex);
        }
        finally
        {
            Interlocked.Decrement(ref _runningCommands);
        }
    });

    private void HandleRenderCommand(RendererCommand command, int size)
    {
        Interlocked.Increment(ref _runningCommands);
        try
        {
            if (!_closing) HandleRenderCommand(command);
        }
        //the queue would stop for good. without init nothing works, so that may still fail
        catch (Exception ex) when (_initReceived && command is not RendererInitData)
        {
            if (!_closing) GD.PushError($"Can't handle {command.GetType().Name}: {ex}");
        }
        finally
        {
            Interlocked.Decrement(ref _runningCommands);
        }
    }
    private void HandleRenderCommand(RendererCommand command)
    {
        if (command is KeepAlive) return;

        if (!_initReceived)
        {
            _initData = command as RendererInitData ?? throw new Exception();
            _initReceived = true;

            GD.Print($"Shared memory prefix: {_initData.sharedMemoryPrefix}");
            GD.Print($"Main process PID: {_initData.mainProcessId}");
            _bootstrapper.WatchHost(_initData.mainProcessId);
            GD.Print($"Debug frame pacing: {_initData.debugFramePacing}");
            GD.Print($"Output device: {_initData.outputDevice}");

            // Send some fake data for now
            SharedMemory = new SharedMemoryAccessor(_initData.sharedMemoryPrefix);
            //"-Screen" as an argument of Resonite, unity doesn't use the headset then either
            var useXR = HeadOutputManager.Instance.IsXR && _initData.outputDevice is not (HeadOutputDevice.Screen or HeadOutputDevice.Screen360);
            if (!useXR) HeadOutputManager.Instance.DisableXR();
            if (!useXR && _initData.outputDevice is HeadOutputDevice.SteamVR or HeadOutputDevice.WindowsMR or HeadOutputDevice.Oculus)
                GD.PushWarning("VR: the host asks for a headset, but there's none. Starting on the desktop");
            RendererInitResult rendererInitResult = new RendererInitResult
            {
                rendererIdentifier = "Renderite.Godot",
                actualOutputDevice =
                    useXR
                        ? HeadOutputDevice.SteamVR
                        : HeadOutputDevice.Screen, // This is a lie, no SteamVR to be found here
                stereoRenderingMode = "MultiPass",
                maxTextureSize = 16384,
                isGPUTexturePOTByteAligned = true,
                supportedTextureFormats = Enum.GetValues<TextureFormat>().Where(i => i.Supported()).ToList()
            };
            PrimaryMessagingManager.SendCommand(rendererInitResult);
        }
        else
        {
            switch (command)
            {
                case RendererInitFinalizeData initFinalize:
                    _initFinalized = true;
                    PackerMemoryPool.Instance.Return(initFinalize);
                    GD.Print("Init finalized!");
                    break;
                case FrameSubmitData submitData:
                    _frameData = submitData;
                    _frameReceived.Set();
                    break;
                case FreeSharedMemoryView freeSharedMemoryView:
                    SharedMemory.ReleaseView(freeSharedMemoryView.bufferId);
                    break;
                default:
                    AssetManager.HandleRenderCommand(command);
                    break;
            }
        }
    }

    private void HandleMessagingFailure(Exception ex)
    {
        if (_closing) return;
        GD.Print("Exception in messaging system:\n" + ex);
    }
}
