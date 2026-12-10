# Camera Sync

Nikon Z5 → Windows 10/11 → Samba NAS → Immich external library.
Initial prototype; verify both camera storage roots on actual hardware before trusting unattended import.

## Build / run

Install .NET 8 SDK on Windows:

```powershell
dotnet run --project CameraSync/CameraSync.csproj
```

Or download the Windows build artifact from GitHub Actions and run CameraSync.exe from the extracted directory.

The application lives in the notification area. Right-click its icon:
- **Settings**: enter an existing UNC path (e.g. `\\nas\photos\Nikon`) or mapped drive path. Windows handles SMB credentials.
- **Inspect camera (read only)**: enumerate storage roots, files, sizes, timestamps; see logs. This is also the default when no NAS path is configured.
- **Sync now**: manually request an import.
- **Open logs**: open `%LOCALAPPDATA%\CameraSync`.

Default camera filter is "Z 5" (punctuation and spaces ignored); change it if Windows reports another name.
Connect the powered-on Z5 via USB. The app polls WPD/PTP every five seconds, imports once per connection, and retries failed automatic imports after 30 seconds. It never deletes, moves, or edits camera objects.

## Storage behavior

- Enumerate every WPD storage directory recursively; the Z5 must expose both physical cards through WPD.
- Import NEF and JPEG independently, plus MOV/MP4/TIFF.
- Compare full SHA-256 content hashes, not filenames, across both cards and past imports; SQLite history is stored locally.
- Each file is downloaded locally, checked against the advertised size, hashed, copied to a NAS staging file, hash-verified, then renamed into the final archive. Existing files are never overwritten.
- Archive layout: `YYYY/YYYY-MM-DD/DSC_0001.NEF`, based on WPD modification time (not yet EXIF capture time); unknown dates use `undated/`. Conflicting names get a hash suffix.
- The NAS root must exist; offline NAS is an error. A failed transfer is not marked as imported.
- Strict deduplication downloads files again on reconnect and checks matching NAS files. Fast metadata-based skip, index rebuild, multiple-PC coordination, startup registration, progress counters and cancellation of blocking WPD calls are future work.
- Abrupt process termination can leave .partial files. No source deletion or reverse synchronization.

## Immich

Bind mount the same NAS directory into the Immich server as read-only, e.g.:

```yaml
volumes:
  - /mnt/nas/photos/Nikon:/external/nikon:ro
```

Create an External Library, add `/external/nikon` as its import path, exclude `**/.camera-sync-staging/**` and `**/*.partial`, and enable periodic scanning. No Immich upload API is used, so Samba remains the source of truth. Immediate API-triggered scanning is not implemented yet. See https://docs.immich.app/guides/external-library/.

## Hardware verification checklist

- Inspect Z5 with both SD cards inserted; check storage roots and count of NEF/JPEG on each.
- Test both backup and RAW/JPEG split modes; ensure identical copies are stored once and different contents preserved.
- Test interruption during transfer, NAS offline, filename collisions, and reconnect.
- Check external library visibility and unchanged originals.

This prototype is not yet verified on a physical Z5.
