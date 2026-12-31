# Renderite.Godot

A work-in-progress alternative rendering frontend for Resonite.

[Uses Godot 4.8 .NET](https://godotengine.org/releases/4.8/)

Mods aren't needed. If you have [ResoniteModLoader](https://github.com/resonite-modding-group/ResoniteModLoader), it's loaded for your other mods.

## Building and running
Open the project in Godot and run it. Resonite is found in your Steam libraries, otherwise add `--resonitepath <path>` at the beginning of the launch args (Debug -> Customize Run Instances). Without VR, start it with `--xr-mode off` and Resonite with `-Screen`.

The libraries it's built with come from Resonite if its folder is in `Renderite.Godot.csproj`, and from NuGet if it isn't.

You can also change the dotnet executable with `--executable <path>`. Resonite args are specified after `--resoniteargs`.

`python tools/tests/run.py` tests the texture formats and the parser of shader files in a few seconds, without Resonite. It needs Godot's path in the environment variable `GODOT`.

### Run Renderite.Host.dll separately
By default Renderite.Godot handles launching Resonite for you. If you'd like to launch it independently you can use `--noautolaunch`, which will simply print out the shmprefix you have to give to Renderite.Host.dll:
```
dotnet Renderite.Host.dll -shmprefix <prefix here>
```

## Releases
`tools/package/package.py` makes the downloads from a commit: a zip and an installer for Windows, a tar.gz for Linux. Pushing a tag like `v0.1.0-alpha.1` does the same on GitHub and makes a draft release, which has to be published by hand. If Resonite updates `Renderite.Shared`, change its version in `Renderite.Godot.csproj`.
