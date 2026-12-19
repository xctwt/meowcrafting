# Meowcrafting

One-click launcher for the Meowcrafting 7 modpack (Minecraft 1.7.10, Forge 10.13.4.1614).

Press **Play** and the launcher sets everything up:

- Java 8 (Eclipse Temurin), Minecraft 1.7.10 and Forge
- the modpack, from this repository's GitHub Releases
- updates on later launches, downloading only changed files
- your `options.txt`, worlds, screenshots and edited configs are kept

Sign in with a Microsoft account or play with a nickname. Memory and extra Java arguments are in Settings.

Builds for Windows, macOS (Intel and Apple Silicon via Rosetta) and Linux.

## Layout

| Folder | What it is |
|---|---|
| `Launcher/` | The launcher (C#, .NET 10, Avalonia) |
| `Launcher/Assets/channel.json` | Update channel URL, signing public key, server address |
| `ReleaseTool/` | Builds and signs a modpack release. See `ReleaseTool/README.md` |

## Publishing a modpack update

To include self-update launcher binaries, publish the launcher for each RID first, then pass `--launcher-dir` and `--launcher-version` to `ReleaseTool`:

```powershell
foreach ($rid in "win-x64", "linux-x64", "osx-x64") {
  dotnet publish Launcher -c Release -r $rid --self-contained `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:Version=1.2.3 -o "Packaging/publish/$rid"
}

dotnet run --project ReleaseTool -- publish `
  --zip "Meowcrafting 7 v7.12.zip" --overlay overlay `
  --output release --version 7.12.1 `
  --key C:\keys\meowcrafting-private.pem --github `
  --launcher-dir Packaging/publish --launcher-version 1.2.3

gh release create v7.12.1 release/* --title "7.12.1"
```

Omit `--launcher-dir` and `--launcher-version` to publish a modpack-only update (any older `launcher-*` files in `release` are removed). Missing RIDs are skipped as long as at least one binary is present. Reuse the same `release` folder each time. Upload every file in it, `manifest.json` last. The private key must never be committed.

## Building the launcher

```powershell
dotnet publish Launcher -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

Use `osx-x64` or `linux-x64` for the other platforms.

## Credits

- Logo lettering uses [MineCrafter](https://www.dafont.com/minecrafter.font) by MadPixel (free for non-commercial use).
- Game installation uses [CmlLib.Core](https://github.com/CmlLib/CmlLib.Core).

Not affiliated with Mojang or Microsoft.
