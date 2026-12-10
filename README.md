# Camera Sync

<img src="CameraSync/Assets/CameraSync.svg" alt="CameraSync icon" width="96" height="96">

Nikon Z5 → Windows 10/11 → Samba NAS → Immich external library.
Initial prototype; verify both camera storage roots on actual hardware before trusting unattended import.

## Install / update / uninstall (Windows x64)

1. Open [GitHub Releases](https://github.com/junt1458/z5-nas-sync/releases/latest) (no sign-in required).
2. Download `CameraSync-Setup-<version>-win-x64.exe` and run it. The installer is self-contained: no separate .NET runtime or administrator rights are required. It installs into `%LOCALAPPDATA%\Programs\CameraSync`, adds Start menu entries, and honors the startup setting (enabled on a fresh install).
3. Launch Camera Sync from the Start menu. The tray icon shows the installed version and **Check for updates…** opens the latest release in your browser.

**Update:** wait for the current sync to finish, exit Camera Sync from the tray, download the newer installer, and run it over the existing installation. The installer uses a stable application ID and installation path; settings, SQLite history, SD card registrations and logs remain in `%LOCALAPPDATA%\CameraSync`. An active instance blocks install/uninstall rather than being forcibly terminated.

**Uninstall:** exit the tray application, then use Windows Settings → Apps → Installed apps → Camera Sync → Uninstall, or the Start menu uninstall shortcut. Application files, shortcuts and the CameraSync startup registry value are removed. NAS photos, SD card markers and local settings/history are deliberately preserved, so reinstalling can resume prior syncs. For an explicit clean reset after uninstall, back up and manually remove `%LOCALAPPDATA%\CameraSync`; this does not remove NAS files.

The repository is public. Updates are downloaded from GitHub Releases in the browser; no embedded GitHub credential or unattended auto-update is used. The installer is currently unsigned, so Windows may display a publisher/SmartScreen warning. Verify the source and the SHA-256 file published beside the installer before running it.

### Silent deployment

```powershell
Start-Process .\CameraSync-Setup-0.1.0-win-x64.exe -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-' -Wait
```

### Release process

CI builds and smoke-tests install, in-place reinstall, startup preference preservation, and uninstall. On successful main builds, a GitHub release is created once per new version in `CameraSync/CameraSync.csproj` (e.g. `0.1.1` → `v0.1.1`). Existing release assets are not overwritten; bump the project version for the next release. The installer and SHA-256 checksum are also available in workflow artifacts. Release creation requires repository Actions permissions for the release job.

## Build / run (development)

Install .NET 8 SDK on Windows:

```powershell
dotnet run --project CameraSync/CameraSync.csproj
```

The portable build remains available from GitHub Actions for development/testing. Prefer the installer for normal use. If migrating from the portable build, exit it before installation; the installer updates the startup path and reuses local settings/history. Remove the old portable directory manually after confirming the installed version works.

The application lives in the notification area. Right-click its icon:
- **Settings**: enter an existing UNC path (e.g. `\\nas\photos\Nikon`) or mapped drive path. Windows handles SMB credentials. Enable/disable auto-sync and launch at sign-in independently.
- **Inspect camera (read only)**: enumerate storage roots, files, sizes, timestamps; see logs. This is also the default when no NAS path is configured.
- **Sync now**: manually import from a connected camera or registered SD readers.
- **Verify and sync**: bypass the source cache and read all media again.
- **Dashboard** (also double-click the tray icon): live file progress, last 200 sync attempts, and NAS folder/available capacity.
- **Register SD card**: fallback for cameras that reject marker writes; select a removable drive previously synced through the camera.
- **Open logs**: open `%LOCALAPPDATA%\CameraSync`.

Default camera filter is "Z 5" (punctuation and spaces ignored); change it if Windows reports another name.
Connect the powered-on Z5 via USB. The app polls WPD/PTP every five seconds, imports once per connection, and retries failed automatic imports after 30 seconds. It never deletes, moves, or edits media objects; the only intended source write is an enrollment marker after successful import.

## Windows startup and notifications

- Startup is enabled by default (including existing settings without the new field). On launch, the app registers its quoted executable path under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value `CameraSync`. No administrator rights or service are needed.
- Turn off **Start Camera Sync when I sign in** in Settings to remove the registration. Exit only stops the running instance; it does not disable startup.
- Use the installed application or a stable extracted development directory. If registration fails, check Settings and the log. Windows startup policies or Task Manager settings may still prevent launch.
- The tray icon requests Windows notifications on sync start, successful completion, and the first error of a sync session. Completion shows new imports across retries, duplicates in the final scan, and storage-root count. Failed attempts retry after 30 seconds; they do not spam repeated start/error notices.
- A new manual sync or camera reconnect starts a new session. Read-only inspections have separate completion/error notices. Windows notification preferences or Do Not Disturb may suppress balloons.
- With auto-sync disabled, connecting the camera does not import; **Sync now** still works. Settings changes take effect after the current blocking import finishes.

## Storage behavior

- Enumerate every WPD storage directory recursively; the Z5 must expose both physical cards through WPD.
- Import NEF and JPEG independently, plus MOV/MP4/TIFF.
- Compare full SHA-256 content hashes across both cards and past imports; SQLite history is stored locally. On a registered card, its ID, relative path, size and modification time identify a cached source. The archived NAS file must still match its stored SHA-256 before skipping the source read. If metadata is missing or differs, or the NAS file was changed/deleted, read and hash the source again.
- Deduplication also searches existing NAS media of the same size and verifies SHA-256 if the SQLite mapping is missing or stale, even across date folders and manually moved files. The NAS index is built lazily once per archive instance. Existing duplicate files are never deleted. Identical files on different cards may still need an initial source read to prove equality; same name/size alone is not sufficient. Logs show storage root, NEW, SKIP SHA256, SKIP cache and NAME COLLISION.
- Nikon Z5 JPEG/NEF backup copies: the Nikon MakerNote FileInfo (0x00b8, version 0100) MemoryCardNumber field can differ between slots. In addition to exact SHA-256, compare SHA-256 with only this two-byte field normalized to zero (recognized Z5 files and slot values 0/1 only, files up to 128 MiB). All other bytes must match. Unknown/malformed metadata falls back to exact hashing; original files are never edited. Logs identify this as `SKIP NIKON BACKUP`. RAW and JPEG remain separate; existing duplicates are not deleted.
- Metadata-only source identity is an optimization, not cryptographic proof of unchanged source contents. Use **Verify and sync** after editing source files or if same-size/same-timestamp changes are suspected.
- Each file is downloaded locally, checked against the advertised size, hashed, copied to a NAS staging file, hash-verified, then renamed into the final archive. Existing files are never overwritten.
- Archive layout: `YYYY/YYYY-MM-DD/DSC_0001.NEF`, based on WPD modification time (not yet EXIF capture time); unknown dates use `undated/`. Conflicting names get a hash suffix.
- The NAS root must exist; offline NAS is an error. A failed transfer is not marked as imported.
- Unregistered camera storage uses full source hashing. Cards that reject marker creation cannot use the camera-side fast cache until the marker becomes readable. Index rebuild, multi-PC coordination, byte-level progress and cancellation of blocking WPD calls are future work.
- Abrupt process termination can leave .partial files. No source deletion or reverse synchronization.

## SD card reader

After a successful camera import of a nonempty storage, Camera Sync attempts to write a 32-character random card identifier in `CAMSYNC.ID` at the storage root, verifies it through WPD, and records that ID on the PC. The marker does not contain credentials or NAS paths. Each card is registered independently. Removable drives are eligible if they carry a locally registered marker or have the exact volume label `NIKON Z 5` (case-insensitive). Label-only cards use full content verification; the registered-card source cache is reserved for trusted markers. Only the `DCIM` tree is scanned. Reader sessions are tracked by drive and volume serial plus marker identity, and completed sessions do not rerun on each poll. For Z5 the WPD path requires a Nikon USB VID and excludes storage proxies so the same reader is not scanned through both interfaces. Logs distinguish `READER scan` and `WPD camera scan`. Media are never removed from the card.

Some PTP cameras refuse arbitrary file writes or hide the marker. In that case insert the card in a reader and choose **Register SD card**. The app requires at least one exact SHA-256 match against media previously processed through the camera for this NAS destination, and then writes the marker. Registration does not overwrite an existing marker. This is an explicit fallback, not proof of physical-card identity. Formatting a card removes its marker; the Nikon Z5 volume label still enables automatic reader import, but reenroll to enable the trusted-card cache. A different PC does not automatically trust these markers. Readers presenting cards as fixed disks are not auto-enumerated in this version.

## Dashboard and NAS capacity

The dashboard displays scan/import phase, current file, processed/total files, new/skipped/error counts, and up to 200 most recent import attempts (including retries). History is stored locally in `runs.jsonl`. Progress is file-based, not byte-based.

NAS capacity is refreshed when opening the dashboard or pressing Refresh. Folder usage is the sum of logical file sizes (not filesystem allocated blocks), excluding staging and reparse points. Available/total capacity is reported by Windows/SMB and may reflect the share quota or backing volume, rather than a dedicated folder quota. The recursive usage scan runs off the UI thread and may take time; it does not run every poll.

## Immich

Bind mount the same NAS directory into the Immich server as read-only, e.g.:

```yaml
volumes:
  - /mnt/nas/photos/Nikon:/external/nikon:ro
```

Create an External Library, add `/external/nikon` as its import path, exclude `**/.camera-sync-staging/**` and `**/*.partial`, and enable periodic scanning. No Immich upload API is used, so Samba remains the source of truth. Periodic scanning is the intended integration; no Immich API key or API-triggered scanning is required. See https://docs.immich.app/guides/external-library/.

## Hardware verification checklist

- Inspect Z5 with both SD cards inserted; check storage roots and count of NEF/JPEG on each.
- Test both backup and RAW/JPEG split modes; ensure identical copies are stored once and different contents preserved.
- Test interruption during transfer, NAS offline, filename collisions, and reconnect.
- Check external library visibility and unchanged originals.
- Verify marker creation/readback on each Z5 slot, then insert each card in the reader; ensure unrelated removable media are ignored.
- Reconnect registered cards and confirm cached duplicates skip source reads, verify mode reads all files, and missing/modified NAS files are recovered.
- Check dashboard progress/history and NAS capacity against Windows share properties.
- Check start/completion/error notifications; disconnect the NAS and verify repeated retries do not produce repeated error balloons.
- Check launch at Windows sign-in, disable it in Settings, and verify the startup registry entry is removed.

This prototype is not yet verified on a physical Z5.
