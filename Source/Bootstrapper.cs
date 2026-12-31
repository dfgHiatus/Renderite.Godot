using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using Cloudtoid.Interprocess;
using Godot;
using Environment = System.Environment;

namespace Renderite.Godot.Source;

public class Bootstrapper
{
    public readonly string ShmPrefix;
    private readonly ISubscriber _bootstrapperIn;
    private readonly IPublisher _bootstrapperOut;

    private Process _resoniteProcess;
    private readonly Action _onExit;
    public bool ResoniteQuit { get; private set; }

    public Bootstrapper(Action onExit)
    {
        _onExit = onExit;

        const string safeChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var rnd = new Random();
        ShmPrefix = new string(Enumerable.Range(0, 16)
            .Select(_ => safeChars[rnd.Next(safeChars.Length)]).ToArray());

        _bootstrapperIn = new QueueFactory().CreateSubscriber(
            new QueueOptions($"{ShmPrefix}.bootstrapper_in", 8192L, deleteOnDispose: true)
        );
        _bootstrapperOut = new QueueFactory().CreatePublisher(
            new QueueOptions($"{ShmPrefix}.bootstrapper_out", 8192L, deleteOnDispose: true)
        );

        GD.Print("Bootstrapper queue created.");
    }

    public void LaunchResonite(string resonitePath, string dotnetExecutable, string[] hostArgs, string[] resoniteArgs)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = dotnetExecutable,
            WorkingDirectory = resonitePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        string[] args = [..hostArgs, "-shmprefix", ShmPrefix, ..resoniteArgs, "-renderer", Process.GetCurrentProcess().ProcessName];
        foreach (var arg in args) startInfo.ArgumentList.Add(arg);

        _resoniteProcess = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        _resoniteProcess.OutputDataReceived += (sender, e) =>
        {
            if (e.Data != null) WhileRunning(() => GD.Print($"[Resonite] {e.Data}"));
        };
        _resoniteProcess.ErrorDataReceived += (sender, e) =>
        {
            if (e.Data != null) WhileRunning(() => GD.PrintErr($"[Resonite] {e.Data}"));
        };
        _resoniteProcess.Exited += (sender, e) =>
        {
            ResoniteQuit = true;
            WhileRunning(() =>
            {
                GD.Print($"Resonite process quit with code {_resoniteProcess.ExitCode}.");
                _onExit?.Invoke();
            });
        };

        GD.Print($"Starting Resonite with args {string.Join(" ", args.Select(i => i == "" || i.Contains(' ') ? $"\"{i}\"" : i))}");
        try
        {
            _resoniteProcess.Start();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Startup.ResoniteInstall.Tell($"Resonite can't be started with {dotnetExecutable}: {e.Message}\n\nStart Resonite normally once, it installs the .NET runtime it needs.");
            _onExit?.Invoke();
            return;
        }
        _resoniteProcess.BeginOutputReadLine();
        _resoniteProcess.BeginErrorReadLine();
    }

    /// <summary>
    /// Notices when the host quits, if it was started separately. Call this while it's surely running, its id can belong to another process later
    /// </summary>
    public void WatchHost(int processId)
    {
        if (_resoniteProcess is not null) return;
        try
        {
            _resoniteProcess = Process.GetProcessById(processId);
            _resoniteProcess.Exited += (sender, e) =>
            {
                ResoniteQuit = true;
                WhileRunning(() => _onExit?.Invoke());
            };
            _resoniteProcess.EnableRaisingEvents = true;
        }
        catch (Exception e) //it runs as another user, for example
        {
            GD.PushWarning($"Can't watch the Resonite process, this program has to be ended by hand if it crashes: {e.Message}");
        }
    }

    private readonly object _lock = new();
    private volatile bool _stopped;
    /// <summary>
    /// For other threads: Resonite can outlive the renderer for a moment, and using anything of godot after it closed crashes
    /// </summary>
    private void WhileRunning(Action action)
    {
        lock (_lock)
            if (!_stopped) action();
    }
    /// <summary>
    /// Call this before godot closes
    /// </summary>
    public void Stop()
    {
        lock (_lock) _stopped = true;
    }

    public bool TryGetQueueConnection(out string queueName, out long queueCapacity)
    {
        queueName = null;
        queueCapacity = 0;

        if (!_bootstrapperIn.TryDequeue(CancellationToken.None, out var result)) return false;
        var queueArgs = Encoding.UTF8.GetString(result.Span).Split("ARGS=")[1].Split(' ');
        queueName = queueArgs[1];
        queueCapacity = long.Parse(queueArgs[3]);

        _bootstrapperOut.TryEnqueue(Encoding.UTF8.GetBytes("RENDERITE_STARTED:" + Environment.ProcessId));
        StartClipboardHandlerThread();
        return true;
    }

    private void StartClipboardHandlerThread()
    {
        new Thread(() =>
        {
            while (!_stopped)
            {
                try
                {
                    if (!_bootstrapperIn.TryDequeue(CancellationToken.None, out var result))
                    {
                        Thread.Sleep(10);
                        continue;
                    }

                    var cmd = Encoding.UTF8.GetString(result.Span);
                    if (cmd == "GETTEXT")
                    {
                        var text = DisplayServer.ClipboardHas() ? DisplayServer.ClipboardGet() : "";
                        _bootstrapperOut.TryEnqueue(Encoding.UTF8.GetBytes(text));
                    }
                    else if (cmd.StartsWith("SETTEXT "))
                    {
                        DisplayServer.ClipboardSet(cmd.Substring("SETTEXT ".Length));
                    }
                }
                catch (Exception ex)
                {
                    GD.PrintErr($"Clipboard handler exception: {ex.Message}");
                }
            }
        })
        {
            IsBackground = true,
            Name = "ClipboardHandlerThread"
        }.Start();
    }
}