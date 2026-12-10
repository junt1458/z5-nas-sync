# AGENTS.md — CameraSync

## Project identity and scope

- Repository: `junt1458/z5-nas-sync` (public). Product: CameraSync (UI display name "Camera Sync"), not z5-nas-sync.
- Windows 10/11 x64 tray application, C# / .NET 8 / WinForms; MediaDevices for WPD/PTP and Microsoft.Data.Sqlite for local state.
- Import Nikon Z5 media from both USB camera storage roots or SD card readers into a user-configured Samba/SMB NAS directory. Preserve RAW (NEF), JPEG and supported videos independently.
- NAS is the source of truth. Immich reads a read-only external library via periodic scan; do not introduce a second media store or mandatory Immich API integration.

## Repository layout

- `CameraSync/Program.cs`: startup, tray UI, settings, manual requests and update link.
- `CameraSync/SyncWorker.cs`: source detection, per-connection sessions, import orchestration, retries and notifications.
- `CameraSync/SourceDetection.cs`, `CardRegistry.cs`: WPD vs removable-drive routing, volume identity, trusted SD marker.
- `CameraSync/Archive.cs`: verified archival writes, SQLite history/cache and dedup.
- `CameraSync/NikonBackupHash.cs`: narrowly scoped Nikon Z5 backup equivalence.
- `CameraSync/Dashboard.cs`: file-based progress, run history and NAS capacity.
- `CameraSync/Assets/`: app icon (SVG design and multi-resolution ICO). Keep both consistent when changing artwork.
- `installer/CameraSync.iss`: per-user Inno Setup package.
- `tests/ArchiveTests/`: executable regression tests using synthetic fixtures.
- `.github/workflows/windows.yml`: tests, build, publish, installer smoke tests and versioned GitHub Releases.

## Non-negotiable data safety

- Never delete or modify originals on camera/SD, or silently delete existing NAS media. The only intended source write is an explicitly supported enrollment marker `CAMSYNC.ID`; do not overwrite unknown markers.
- Keep the archive layout `YYYY/YYYY-MM-DD/<filename>` (currently source modification timestamp, not EXIF capture time; unknown dates go to `undated/`) unless the owner requests a change.
- Stage, validate size and SHA-256, verify NAS writes, then finalize without overwriting. Only record successful or verified imports. Preserve distinct files even if their names, sizes or times match.
- Strict SHA-256 is the baseline. For recognized Nikon Z5 NEF/JPEG backup copies, normalize only the validated MakerNote FileInfo `MemoryCardNumber` field (tag 0x00B8, version 0100, values 0/1) for comparison. Every other byte must match. Never rewrite the retained file; fail closed on unknown/malformed metadata. Do not replace this with perceptual hashing, name/size-only matching, or broad EXIF stripping.
- Keep RAW and JPEG separate. Cache source metadata only for trusted card identities; verify the retained NAS file, and preserve the full verification mode that bypasses the source cache. Existing NAS files must still be checked when DB mappings are absent or stale.
- SD readers: accept trusted markers or the exact Nikon Z5 volume label; label-only cards must use content verification. Do not import arbitrary removable drives. Separate actual Nikon WPD devices from volume proxies; do not scan a connected source twice. Keep both physical camera slots supported. Failed scans may retry; successful scans must not repeat until reconnect/manual sync.
- Do not publish user photographs, camera serials, NAS paths, credentials, private logs or SQLite databases. Use synthetic fixtures for tests. Keep temporary and staging files out of Immich.

## Development and verification

- Prefer targeted changes with clear logging and readable C#; preserve the existing architecture and avoid unnecessary dependencies or breaking settings migrations.
- Never block the WinForms UI with device/NAS I/O; keep WPD work on its appropriate worker thread. Distinguish errors, retries, skips and successful saves in logs/history.
- NAS capacity: report logical folder bytes separately from SMB-reported available/total bytes; do not imply a folder quota.
- Run from the repository root:
  - `dotnet run --project tests/ArchiveTests/ArchiveTests.csproj -c Release`
  - `dotnet build CameraSync/CameraSync.csproj -c Release`
  - `dotnet publish CameraSync/CameraSync.csproj -c Release -r win-x64 --self-contained true -o publish`
- Add regression cases for any changed dedup, cache, source routing or archive behavior. Test same-content slot copies, distinct same-name/same-size media, RAW/JPEG pairs, missing DB or NAS files, and unknown metadata as relevant.
- Check the Windows installer smoke test for packaging changes. Explicitly distinguish source review, automated tests, and real hardware testing; never claim a physical Z5/SD/NAS test without evidence.

## Installation, releases and commits

- Keep the executable `CameraSync.exe`, installation directory `%LOCALAPPDATA%\Programs\CameraSync`, data directory `%LOCALAPPDATA%\CameraSync`, startup registry value `CameraSync`, mutex `Local\CameraSync`, and installer AppId stable for in-place updates.
- Installation is per-user and self-contained, with no admin requirement. Preserve settings, SQLite, registered cards and history on update/uninstall. Never remove NAS files or force-close an active sync during packaging.
- Use the new repository URL for all links. Update checks open GitHub Releases; do not embed tokens.
- For a user-facing release, increment `<Version>` in `CameraSync/CameraSync.csproj` once per coherent change. CI publishes immutable versioned releases with installer SHA-256; do not overwrite existing releases.
- Use focused Conventional Commits (e.g. `fix: ...`, `feat: ...`, `docs: ...`). For AI-assisted commits include `Co-authored-by: ChatGPT <chatgpt@users.noreply.github.com>` (or the applicable agent's co-author trailer).
- Respect unrelated changes and current branch history. Do not force-push or rewrite history. Update README when behavior or deployment changes. Report the commit, CI result or pending state, and any remaining real-device checks.
