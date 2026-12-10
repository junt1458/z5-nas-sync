# Camera Sync

Nikon Z5 → Windows 10/11 → Samba NAS → Immich external library.
Initial prototype; verify both camera storage roots on actual hardware before trusting unattended import.

## Build / run

Install .NET 8 SDK on Windows:

```powershell
dotnet run --project CameraSync/CameraSync.csproj
```

Or download the Windows build artifact from GitHub Actions, extract the entire directory to a permanent location (e.g. `%LOCALAPPDATA%\Programs\CameraSync`), and run `CameraSync.exe`. Do not move or delete the directory while startup is enabled.

The application lives in the notification area. Right-click its icon:
- **Settings**: enter an existing UNC path (e.g. `\\nas\photos\Nikon`) or mapped drive path. Windows handles SMB credentials. Enable/disable auto-sync and launch at sign-in independently.
- **Inspect camera (read only)**: enumerate storage roots, files, sizes, timestamps; see logs. This is also the default when no NAS path is configured.
- **Sync now**: manually request an import.
- **Open logs**: open `%LOCALAPPDATA%\CameraSync`.

Default camera filter is "Z 5" (punctuation and spaces ignored); change it if Windows reports another name.
Connect the powered-on Z5 via USB. The app polls WPD/PTP every five seconds, imports once per connection, and retries failed automatic imports after 30 seconds. It never deletes, moves, or edits camera objects.

## Windows startup and notifications

- Startup is enabled by default (including existing settings without the new field). On launch, the app registers its quoted executable path under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value `CameraSync`. No administrator rights or service are needed.
- Turn off **Start Camera Sync when I sign in** in Settings to remove the registration. Exit only stops the running instance; it does not disable startup.
- Use a stable extracted application directory. If registration fails, check Settings and the log. Windows startup policies or Task Manager settings may still prevent launch.
- The tray icon requests Windows notifications on sync start, successful completion, and the first error of a sync session. Completion shows new imports across retries, duplicates in the final scan, and storage-root count. Failed attempts retry after 30 seconds; they do not spam repeated start/error notices.
- A new manual sync or camera reconnect starts a new session. Read-only inspections have separate completion/error notices. Windows notification preferences or Do Not Disturb may suppress balloons.
- With auto-sync disabled, connecting the camera does not import; **Sync now** still works. Settings changes take effect after the current blocking import finishes.

## Storage behavior

- Enumerate every WPD storage directory recursively; the Z5 must expose both physical cards through WPD.
- Import NEF and JPEG independently, plus MOV/MP4/TIFF.
- Compare full SHA-256 content hashes, not filenames, across both cards and past imports; SQLite history is stored locally.
- Each file is downloaded locally, checked against the advertised size, hashed, copied to a NAS staging file, hash-verified, then renamed into the final archive. Existing files are never overwritten.
- Archive layout: `YYYY/YYYY-MM-DD/DSC_0001.NEF`, based on WPD modification time (not yet EXIF capture time); unknown dates use `undated/`. Conflicting names get a hash suffix.
- The NAS root must exist; offline NAS is an error. A failed transfer is not marked as imported.
- Strict deduplication downloads files again on reconnect and checks matching NAS files. Fast metadata-based skip, index rebuild, multiple-PC coordination, detailed per-file progress counters and cancellation of blocking WPD calls are future work.
- Abrupt process termination can leave .partial files. No source deletion or reverse synchronization.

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
- Check start/completion/error notifications; disconnect the NAS and verify repeated retries do not produce repeated error balloons.
- Check launch at Windows sign-in, disable it in Settings, and verify the startup registry entry is removed.

This prototype is not yet verified on a physical Z5.
