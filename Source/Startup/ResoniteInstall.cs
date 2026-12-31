using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Godot;
using Microsoft.Win32;
using Environment = System.Environment;
using FileAccess = System.IO.FileAccess;

namespace Renderite.Godot.Source.Startup;

/// <summary>
/// Finds Resonite and what's needed to start it, and tells the user what's missing. An exported build has no arguments from the editor, so
/// everything has to work without any
/// </summary>
public static class ResoniteInstall
{
    private const string AppId = "2519830";
    private const string HostName = "Renderite.Host.dll";
    private const string ModLoader = "Libraries/ResoniteModLoader.dll";
    private const string SettingsPath = "user://startup.cfg";
    private const string Section = "resonite";

    //nobody would close the messages in these
    private static bool Quiet => QaMode.Enabled || OS.HasFeature("editor") || DisplayServer.GetName() == "headless";

    public static bool IsValid(string path)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(path) && File.Exists(Path.Combine(path, HostName));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// The folder of Resonite: from the arguments, the one chosen before, or from Steam. Null if there's none
    /// </summary>
    public static string Find(string fromArguments)
    {
        if (fromArguments is not null)
        {
            if (IsValid(fromArguments)) return fromArguments;
            GD.PushWarning($"Resonite isn't in {fromArguments}, looking for it elsewhere");
        }
        return Candidates().FirstOrDefault(IsValid);
    }
    private static IEnumerable<string> Candidates()
    {
        yield return ReadSetting("path");
        foreach (var steam in SteamFolders().Where(Directory.Exists))
        foreach (var library in Libraries(steam))
        {
            var apps = Path.Combine(library, "steamapps");
            yield return Path.Combine(apps, "common", ReadValues(Path.Combine(apps, $"appmanifest_{AppId}.acf"), "installdir").FirstOrDefault() ?? "Resonite");
        }
    }
    private static IEnumerable<string> SteamFolders()
    {
        if (OperatingSystem.IsWindows())
        {
            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string path) yield return path;
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
            yield break;
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, ".local/share/Steam");
        yield return Path.Combine(home, ".steam/steam");
        yield return Path.Combine(home, ".var/app/com.valvesoftware.Steam/.local/share/Steam"); //flatpak
        yield return Path.Combine(home, "snap/steam/common/.local/share/Steam");
    }
    private static IEnumerable<string> Libraries(string steam) => ReadValues(Path.Combine(steam, "steamapps", "libraryfolders.vdf"), "path").Prepend(steam);
    /// <summary>
    /// All values with this key in one of Steam's text files
    /// </summary>
    private static IEnumerable<string> ReadValues(string file, string key)
    {
        try
        {
            //Steam can have it open for writing
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return Regex.Matches(reader.ReadToEnd(), $"\"{key}\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.IgnoreCase)
                .Select(i => Regex.Replace(i.Groups[1].Value, @"\\(.)", "$1")).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Asks the user for the folder
    /// </summary>
    /// <param name="onChosen">Gets null if they don't choose one</param>
    public static void Ask(Action<string> onChosen)
    {
        const string message = "Resonite wasn't found in any of your Steam libraries.";
        if (Quiet || !DisplayServer.HasFeature(DisplayServer.Feature.NativeDialogFile))
        {
            Tell(message + "\n\nInstall it with Steam, or start this program with --resonitepath and its folder.");
            onChosen(null);
            return;
        }
        Tell(message + "\n\nIf it's installed, choose its folder next. It's the one with Resonite.exe in it.");
        DisplayServer.FileDialogShow("Resonite's folder", "", "", false, DisplayServer.FileDialogMode.OpenDir, [], Callable.From((bool chosen, string[] paths, int _) =>
        {
            var path = chosen ? paths.FirstOrDefault() : null;
            if (IsValid(path)) WriteSetting("path", path);
            else if (path is not null)
            {
                Tell($"This isn't Resonite's folder, there's no {HostName} in it:\n{path}");
                path = null;
            }
            onChosen(path);
        }));
    }

    /// <summary>
    /// Adds the mod loader to the arguments for Resonite if the user has it, for their mods. This program doesn't need it
    /// </summary>
    public static string[] AddModLoader(string resonite, string[] arguments)
    {
        if (arguments.Any(i => i.Contains("ResoniteModLoader", StringComparison.OrdinalIgnoreCase))) return arguments;
        //older versions of it were installed in the main folder
        var file = new[] { ModLoader, "ResoniteModLoader.dll" }.FirstOrDefault(i => File.Exists(Path.Combine(resonite, i)));
        return file is null ? arguments : ["-LoadAssembly", file, .. arguments];
    }

    /// <summary>
    /// Tells the user if Resonite changed since this program was made
    /// </summary>
    public static void Check(string resonite)
    {
        //the host and the renderer have to agree about the messages between them, and don't check that themselves
        var own = GetCommit(typeof(Renderite.Shared.RendererInitData).Assembly.GetCustomAttributes(false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion);
        var other = GetCommit(System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(resonite, "Renderite.Shared.dll")).ProductVersion);
        if (own is null || other is null || own == other) return;
        GD.PushWarning($"Resonite uses another version of Renderite.Shared: {other}, this program has {own}");
        if (ReadSetting("told_about") == other) return;
        WriteSetting("told_about", other);
        Tell("Resonite was updated since this version of Renderite.Godot was made. It may still work, but if it crashes or looks wrong, " +
            "look for a newer version.\n\nThis message is only shown once.");
    }
    private static string GetCommit(string version) => version?.Split('+') is [_, var commit] ? commit : null;

    /// <summary>
    /// How to run the host: the program, and what comes before the arguments for Resonite
    /// </summary>
    public static (string executable, string[] arguments) GetHostCommand(string resonite, string executable)
    {
        var host = Path.Combine(resonite, HostName);
        if (OperatingSystem.IsWindows())
        {
            var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
            return (executable ?? (File.Exists(installed) ? installed : "dotnet"), [host]);
        }
        //Resonite downloads its own .NET when it's started normally
        var own = Path.Combine(resonite, "dotnet-runtime", "dotnet");
        return (executable ?? (File.Exists(own) ? own : "dotnet"), ["exec", ..GetRuntimeConfig(resonite), host]);
    }
    /// <summary>
    /// The host asks for windows' desktop runtime. Resonite's own start removes that on linux, but every update brings it back, so use a copy
    /// </summary>
    private static string[] GetRuntimeConfig(string resonite)
    {
        try
        {
            var config = JsonNode.Parse(File.ReadAllText(Path.Combine(resonite, "Renderite.Host.runtimeconfig.json")));
            if (config?["runtimeOptions"]?["frameworks"] is not JsonArray frameworks) return [];
            foreach (var framework in frameworks.Where(i => (string)i?["name"] == "Microsoft.WindowsDesktop.App").ToList()) frameworks.Remove(framework);
            var copy = ProjectSettings.GlobalizePath("user://Renderite.Host.runtimeconfig.json");
            File.WriteAllText(copy, config.ToJsonString());
            return ["--runtimeconfig", copy];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            GD.PushWarning($"Can't change the host's runtime config: {e.Message}");
            return [];
        }
    }

    /// <summary>
    /// Shows a message and waits until it's closed
    /// </summary>
    public static void Tell(string message)
    {
        GD.PushWarning(message.Replace("\n\n", " "));
        if (!Quiet) OS.Alert(message, "Renderite.Godot");
    }

    private static string ReadSetting(string key)
    {
        using var file = new ConfigFile();
        return file.Load(SettingsPath) == Error.Ok ? file.GetValue(Section, key, "").AsString() : null;
    }
    private static void WriteSetting(string key, string value)
    {
        using var file = new ConfigFile();
        file.Load(SettingsPath); //keeps the other ones
        file.SetValue(Section, key, value);
        file.Save(SettingsPath);
    }
}
