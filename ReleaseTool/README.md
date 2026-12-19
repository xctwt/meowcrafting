# Meowcrafting ReleaseTool & Signed Pack Updater

Pure .NET 10 BCL signed incremental modpack publisher (`ReleaseTool`) and updater (`Launcher/Updates/PackUpdater.cs`).

## Generate an ECDSA P-256 key pair (offline, outside the output folder)

Do **not** commit or place `private.pem` inside the published output directory.

```powershell
# Example using OpenSSL:
openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out C:\keys\meowcrafting-private.pem
openssl ec -in C:\keys\meowcrafting-private.pem -pubout -out C:\keys\meowcrafting-public.pem
```

Embed only the contents of `meowcrafting-public.pem` in the launcher.

## Publish a release

```powershell
dotnet run --project ReleaseTool -- publish `
  --zip "$env:USERPROFILE\Downloads\Meowcrafting 7 v7.12 (Legacy Launcher).zip" `
  --overlay "C:\path\to\overlay" `
  --output "C:\path\to\public-release" `
  --version "7.12.1" `
  --key "C:\keys\meowcrafting-private.pem"
```

Useful optional flags:
- `--pack-id <id>` (default: `meowcrafting-7`)
- `--channel <name>` (default: `stable`)
- `--sequence <int64>` (default: UTC Unix seconds, or previous manifest `sequence + 1` if higher)
- `--base-url <https://...>` (default: omitted so asset URLs are relative, which works for both HTTPS and `file://`)
- `--manifest-name <name>` (default: `manifest.json`)
- `--github` (emit flat assets adjacent to the manifest for GitHub Releases: deterministic ZIP bundle(s) for small files plus `obj-<sha256>` for each large unique object)
- `--launcher-dir <dir>` (optional folder holding `dotnet publish` outputs: `win-x64/Meowcrafting.exe`, `linux-x64/Meowcrafting`, `osx-x64/Meowcrafting`; missing RIDs are skipped, at least one must exist)
- `--launcher-version <x.y.z>` (launcher version as `MAJOR.MINOR.PATCH` digits; required when `--launcher-dir` is given and vice versa)
- `--small-file-threshold <bytes>` (default: `524288`, i.e. 512 KiB; only used with `--github`)
- `--max-bundle-bytes <bytes>` (default: `134217728`, i.e. 128 MiB; caps each bundle asset size in `--github` mode)
- `--strip-top-level` (strips a single shared wrapper folder in the ZIP if present)
- `--seed <rel-path>` (repeatable; mark an extra file as seed-only)
- `--exclude <path-or-prefix/>` (repeatable; omit entries from publishing)
- `--dry-run` (validate and print summary without writing files)

### Publish with launcher binaries (self-update)

Publish the launcher for each target RID (`win-x64`, `linux-x64`, `osx-x64`), then pass `--launcher-dir` and `--launcher-version` to `ReleaseTool`:

```powershell
foreach ($rid in "win-x64", "linux-x64", "osx-x64") {
  dotnet publish Launcher -c Release -r $rid --self-contained `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:Version=1.2.3 -o "Packaging/publish/$rid"
}

dotnet run --project ReleaseTool -- publish `
  --zip "$env:USERPROFILE\Downloads\Meowcrafting 7 v7.12 (Legacy Launcher).zip" `
  --output "C:\path\to\github-release" `
  --version "7.12.1" `
  --key "C:\keys\meowcrafting-private.pem" `
  --github `
  --launcher-dir "Packaging/publish" `
  --launcher-version "1.2.3"
```

Each present binary is copied flat next to `manifest.json` as `launcher-win-x64.exe`, `launcher-linux-x64`, or `launcher-osx-x64`, and recorded in the signed `launcher` section (`version`, `builds[].rid`, relative `url`, lowercase hex `sha256`, and `size`, max 512 MiB per binary). Because `launcher.builds[].url` must be a single relative filename segment (no `/`, `\`, `..`, or URI scheme), `--base-url` is not applied to launcher asset URLs. Launcher assets are included in GitHub Releases asset count/size checks, and any unreferenced `launcher-*` files in the output folder (including when rerunning without `--launcher-dir`) are removed automatically. `verify --check-objects` verifies local launcher binaries against the signed manifest.

### Publish for GitHub Releases (flat assets)

GitHub Releases limits each release to 1,000 flat assets. Use `--github` to group small unique objects (< 512 KiB) into deterministic ZIP bundle(s) (`small-files.zip`, or `small-files-001.zip`, `small-files-002.zip`, ... if the size cap is exceeded) and emit large unique objects flat as `obj-<sha256>` right next to `manifest.json`:

```powershell
dotnet run --project ReleaseTool -- publish `
  --zip "$env:USERPROFILE\Downloads\Meowcrafting 7 v7.12 (Legacy Launcher).zip" `
  --output "C:\path\to\github-release" `
  --version "7.12.1" `
  --key "C:\keys\meowcrafting-private.pem" `
  --github
```

Upload every file in `C:\path\to\github-release` directly as assets on the GitHub Release, then point the launcher at:

```text
https://github.com/<owner>/<repo>/releases/latest/download/manifest.json
```

`PackUpdater` resolves relative asset URLs against the manifest URL (pinning same-host `/releases/latest/download/<manifest>` redirects to the concrete tag URL `/releases/download/<tag>/<manifest>` without pinning to cross-host CDN URLs), follows HTTPS redirects to `release-assets.githubusercontent.com`, downloads each needed bundle once, verifies its size and SHA-256 before opening it, extracts only expected content-addressed entries, verifies each extracted file's size and SHA-256, and skips bundles whose files are already up to date locally.

The same output also works locally via `file:///C:/path/to/github-release/manifest.json`.

## Verify a published release

```powershell
dotnet run --project ReleaseTool -- verify `
  --manifest "C:\path\to\public-release\manifest.json" `
  --public-key "C:\keys\meowcrafting-public.pem" `
  --check-objects
```

## Output format

Default mode (unchanged):

```text
<output>/
  manifest.json            # Signed ManifestEnvelope JSON
  objects/
    <sha256[0..2]>/
      <sha256>             # Raw content-addressed file bytes
```

`--github` mode (flat assets, no `objects/` directory):

```text
<output>/
  manifest.json            # Signed ManifestEnvelope JSON (with optional bundles[] and launcher)
  small-files.zip          # Or small-files-001.zip, small-files-002.zip, ... if capped
  obj-<sha256>             # One flat asset per unique large object (>= threshold)
  launcher-<rid>[.exe]     # Optional self-update binaries (launcher-win-x64.exe, launcher-linux-x64, launcher-osx-x64)
```

In `--github` mode, each bundle ZIP stores entries flat under their lowercase `<sha256>` name with a fixed DOS timestamp (`1980-01-01T00:00:00Z`) and deterministic ordering. The signed `PackManifest` includes an optional `bundles` array (`id`, `sha256`, `size`, `url`), and bundled `files` entries carry `"bundle": "<id>"`. When `--github` is not used, `bundles` and `bundle` are omitted.

### Signed envelope JSON (`manifest.json`)

```json
{
  "schemaVersion": 1,
  "algorithm": "ECDSA-P256-SHA256",
  "keyId": "<sha256 hex of SPKI DER>",
  "payload": "<base64 of exact UTF-8 PackManifest JSON bytes>",
  "signature": "<base64 of 64-byte IEEE P1363 ECDSA P-256 SHA-256 signature>"
}
```

The signature is computed over:
```text
UTF8("Meowcrafting.PackManifest.v1\n") || decodedPayloadBytes
```

### Decoded `PackManifest` JSON payload

```json
{
  "schemaVersion": 1,
  "packId": "meowcrafting-7",
  "channel": "stable",
  "version": "7.12.1",
  "sequence": 1797666480,
  "publishedAt": "2026-12-19T07:48:00+00:00",
  "files": [
    {
      "path": "mods/example.jar",
      "sha256": "<64 lowercase hex chars>",
      "size": 12345,
      "url": "objects/ab/<sha256>",
      "policy": "managed"
    },
    {
      "path": "options.txt",
      "sha256": "<64 lowercase hex chars>",
      "size": 678,
      "url": "objects/cd/<sha256>",
      "policy": "seed"
    }
  ],
  "launcher": {
    "version": "1.2.3",
    "builds": [
      {
        "rid": "win-x64",
        "url": "launcher-win-x64.exe",
        "sha256": "<64 lowercase hex chars>",
        "size": 12345678
      }
    ]
  }
}
```

`launcher` is omitted when `--launcher-dir` is not supplied.

## File policies & user-data protection

- **`managed`**: Verified against SHA-256, downloaded to `.meowcrafting/staging/<runId>/objects/`, verified before install, and atomically replaced via sibling temp file + `File.Move`.
- **`seed`**: Installed only if missing; never overwritten and never deleted. Always enforced by `PackUpdater` for `options.txt`, `optionsof.txt`, `optionsshaders.txt`, `servers.dat`, `servers.dat_old`, `usercache.json`, `usernamecache.json`, `realms_persistence.json`, and `launcher_profiles.json` (plus any path marked `seed` in the manifest).
- **Protected user directories** (skipped from ZIP in `ReleaseTool`, rejected in overlay, rejected in manifests by `PackUpdater`): `saves/`, `screenshots/`, `logs/`, `crash-reports/`, `backups/`, `replay_recordings/`, `replay_cache/`, `.meowcrafting/`.
- **Obsolete cleanup**: Only files previously recorded in `.meowcrafting/state.json` as `managed`, absent from the new manifest, and whose current on-disk SHA-256 still matches the previously installed SHA-256 are deleted. User-modified obsolete files are preserved.
