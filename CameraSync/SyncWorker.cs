using MediaDevices;
using System.Collections.Concurrent;
using System.Globalization;

namespace CameraSync;

internal sealed class SyncWorker(Func<int> takeRequest, CancellationToken token)
{
    private volatile string status = "Waiting for camera or registered SD card";
    private volatile SyncProgress progress = new();
    private long historyVersion;
    public string Status => status;
    public SyncProgress Progress => progress;
    public long HistoryVersion => Interlocked.Read(ref historyVersion);
    public ConcurrentQueue<SyncNotice> Notices { get; } = new();
    public ConcurrentQueue<string> EnrollmentRequests { get; } = new();
    private readonly Dictionary<string, Session> readers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object LogGate = new();

    private sealed class Session
    {
        public bool Complete, Started, ErrorNotified, Force;
        public DateTime RetryAfter;
        public int Added;
    }

    private sealed record MediaItem(string Name, string RelativePath, long Size, DateTime Modified, Action<Stream> Download);
    private sealed record Storage(string Root, string? Card, bool Enroll, MediaItem[] Files);
    private void Notify(string title, string message, ToolTipIcon icon = ToolTipIcon.Info) =>
        Notices.Enqueue(new SyncNotice(title, message, icon));

    internal static void Log(string message)
    {
        lock (LogGate) File.AppendAllText(Settings.LogPath, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
    }

    private static void TryLog(Exception error) { try { Log(error.ToString()); } catch { } }
    private static string Normalize(string value) =>
        string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    public void Run()
    {
        Session camera = new();
        int pendingMode = 0;
        bool detectionError = false;
        while (!token.IsCancellationRequested)
        {
            MediaDevice[] devices = [];
            try
            {
                var settings = Settings.Load();
                int manual = takeRequest();
                if (manual != 0)
                {
                    camera = new Session { Force = manual == 4 };
                    pendingMode = manual == 3 ? 0 : manual;
                    if (manual != 2) readers.Clear();
                }
                while (EnrollmentRequests.TryDequeue(out var requested))
                    EnrollReader(requested, settings);

                try
                {
                    devices = MediaDevice.GetDevices().ToArray();
                    var match = Normalize(settings.CameraName);
                    if (match.Length == 0) throw new InvalidOperationException("Camera name is empty.");
                    var matching = devices.Where(d => SourceDetection.IsCameraDevice(d.DeviceId, d.FriendlyName, settings.CameraName))
                        .GroupBy(d => d.DeviceId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToArray();
                    detectionError = false;
                    if (matching.Length == 0)
                    {
                        if (camera.Started || camera.Complete) pendingMode = 0;
                        camera = new Session { Force = pendingMode == 4 };
                        if (readers.Count == 0) status = "Waiting for camera or registered SD card";
                    }
                    else if (matching.Length > 1) status = "Multiple matching cameras; disconnect extras";
                    else if (!camera.Complete && DateTime.UtcNow >= camera.RetryAfter)
                    {
                        bool inspect = pendingMode == 2 || string.IsNullOrWhiteSpace(settings.Destination);
                        if (settings.AutoSync || pendingMode != 0 || camera.Started)
                        {
                            // A read-only request remains read-only across retries.
                            if (inspect) pendingMode = 2;
                            var device = matching[0];
                            RunAttempt(camera, device.FriendlyName ?? "Camera", inspect,
                                () => ImportCamera(device, settings, inspect, camera.Force));
                            if (camera.Complete) pendingMode = 0;
                        }
                        else status = "Camera connected; auto-sync disabled";
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception e)
                {
                    TryLog(e);
                    if (!detectionError) { Notify("Camera detection error", "See logs.", ToolTipIcon.Error); detectionError = true; }
                }
                finally
                {
                    foreach (var device in devices) try { device.Dispose(); } catch { }
                    devices = [];
                }

                if (manual != 2) ScanReaders(settings, manual is 1 or 4, manual == 4);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception e) { status = "Error; see logs"; TryLog(e); }
            finally { foreach (var device in devices) try { device.Dispose(); } catch { } }
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        }
    }

    private void RunAttempt(Session session, string source, bool inspect, Action import)
    {
        var start = DateTimeOffset.Now;
        progress = new SyncProgress(source, "Scanning");
        status = inspect ? "Inspecting " + source : "Scanning " + source;
        if (!session.Started)
        {
            session.Started = true;
            if (!inspect) Notify("Sync started", $"{source}: importing to NAS.");
        }
        string result = "Completed", detail = "";
        try
        {
            import();
            session.Complete = true;
            session.Added += progress.Added;
            progress = progress with { Phase = "Completed", File = "" };
            status = inspect ? $"Inspect: {progress.Total} files" : $"Done: {session.Added} new, {progress.Skipped} skipped";
            Notify(inspect ? "Inspection completed" : "Sync completed",
                inspect ? $"{source}: {progress.Total} media files. See logs." :
                $"{source}: {session.Added} new, {progress.Skipped} skipped in final scan.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = "Cancelled";
            progress = progress with { Phase = result };
            throw;
        }
        catch (Exception e)
        {
            result = "Failed"; detail = e.Message;
            session.Added += progress.Added;
            progress = progress with { Phase = "Retry pending" };
            session.RetryAfter = DateTime.UtcNow.AddSeconds(30);
            status = "Error; retrying in 30 seconds";
            TryLog(e);
            if (!session.ErrorNotified)
            {
                Notify(inspect ? "Inspection error" : "Sync error", $"{source}: see logs; retrying.", ToolTipIcon.Error);
                session.ErrorNotified = true;
            }
        }
        finally
        {
            if (!inspect)
            {
                try
                {
                    var p = progress;
                    History.Add(new RunHistory(start, DateTimeOffset.Now, source, result, p.Total,
                        p.Processed, p.Added, p.Skipped, p.Errors, detail));
                    Interlocked.Increment(ref historyVersion);
                }
                catch (Exception e) { TryLog(e); }
            }
        }
    }

    private void ImportCamera(MediaDevice device, Settings settings, bool inspect, bool force)
    {
        Log($"WPD camera scan: {device.FriendlyName}; id={device.DeviceId}; inspect={inspect}");
        device.Connect();
        try
        {
            using var archive = inspect ? null : new Archive(settings.Destination);
            var roots = device.GetDirectories(@"\").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (roots.Length == 0) throw new IOException("No camera storage is visible.");
            var storages = new List<Storage>();
            foreach (var root in roots)
            {
                token.ThrowIfCancellationRequested();
                Log($"Storage root: {root}");
                string? card = null;
                bool enroll = false;
                if (!inspect)
                {
                    try
                    {
                        card = CardRegistry.ReadCamera(device, root, out bool markerExists);
                        if (card == null && !markerExists) { card = CardRegistry.NewId(); enroll = true; }
                    }
                    catch (Exception e) { TryLog(e); }
                }
                var items = new List<MediaItem>();
                foreach (var f in device.GetDirectoryInfo(root).EnumerateFiles("*.*", SearchOption.AllDirectories))
                {
                    token.ThrowIfCancellationRequested();
                    if (!Archive.IsMedia(f.Name)) continue;
                    string path = f.FullName;
                    items.Add(new MediaItem(f.Name, CardRegistry.SourcePath(root, path),
                        checked((long)f.Length), Convert.ToDateTime(f.LastWriteTime, CultureInfo.InvariantCulture),
                        output => device.DownloadFile(path, output)));
                }
                storages.Add(new Storage(root, card, enroll, items.ToArray()));
            }
            progress = progress with { Total = storages.Sum(x => x.Files.Length), Phase = "Importing" };
            foreach (var storage in storages)
            {
                int before = progress.Errors;
                foreach (var item in storage.Files)
                {
                    if (inspect) { Log($"{storage.Root} | {item.RelativePath} | {item.Size} bytes | {item.Modified:O}"); progress = progress with { Processed = progress.Processed + 1 }; }
                    else
                    {
                        Log($"SOURCE storage={storage.Root} | {item.RelativePath} | {item.Size} bytes");
                        Process(archive!, item, storage.Card, true, force);
                    }
                }
                if (!inspect && storage.Enroll && storage.Files.Length > 0 && progress.Errors == before)
                {
                    try { CardRegistry.EnrollCamera(device, storage.Root, storage.Card!); Log($"Registered camera storage: {storage.Root}"); }
                    catch (Exception e)
                    {
                        TryLog(e);
                        Notify("SD marker unavailable", "Camera did not accept marker. Use Register SD card in the reader.", ToolTipIcon.Warning);
                    }
                }
            }
            Log($"Camera: {roots.Length} roots, {progress.Total} files");
            if (progress.Errors > 0) throw new IOException($"{progress.Errors} file errors; see logs.");
        }
        finally { device.Disconnect(); }
    }

    private void ScanReaders(Settings settings, bool manual, bool force)
    {
        if (string.IsNullOrWhiteSpace(settings.Destination)) return;
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var drive in CardRegistry.Drives())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string root = drive.RootDirectory.FullName;
                string? identity = CardRegistry.ReaderIdentity(drive);
                if (identity == null) continue;
                string? card = CardRegistry.ReadDrive(root);
                // Label-only cards are eligible but use full content verification, not the trusted-card cache.
                string key = root + "|" + identity;
                present.Add(key);
                if (!readers.TryGetValue(key, out var session))
                    readers[key] = session = new Session { Force = force };
                if ((!settings.AutoSync && !manual && !session.Started) ||
                    session.Complete || DateTime.UtcNow < session.RetryAfter) continue;
                Log($"READER scan: {root} | volume={drive.VolumeLabel} | identity={identity} | force={session.Force}");
                RunAttempt(session, $"SD {root} ({drive.VolumeLabel})", false, () =>
                {
                    using var archive = new Archive(settings.Destination);
                    var paths = CardRegistry.MediaFiles(root).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    if (CardRegistry.ReaderIdentity(drive) != identity) throw new IOException("SD card changed.");
                    progress = progress with { Total = paths.Length, Phase = "Importing" };
                    foreach (var path in paths)
                    {
                        token.ThrowIfCancellationRequested();
                        if (CardRegistry.ReaderIdentity(drive) != identity) throw new IOException("SD card changed.");
                        var info = new FileInfo(path);
                        var item = new MediaItem(info.Name, CardRegistry.SourcePath(root, path), info.Length,
                            info.LastWriteTime, output => { using var input = File.OpenRead(path); input.CopyTo(output); });
                        Process(archive, item, card, false, session.Force);
                    }
                    if (progress.Errors > 0) throw new IOException($"{progress.Errors} file errors; see logs.");
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) { TryLog(e); }
        }
        foreach (var key in readers.Keys.Where(x => !present.Contains(x)).ToArray()) readers.Remove(key);
    }

    private void EnrollReader(string root, Settings settings)
    {
        try
        {
            if (!CardRegistry.Drives().Any(d => string.Equals(d.RootDirectory.FullName, root, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Select the root of a removable SD card.");
            if (CardRegistry.ReadDrive(root) != null) { Notify("SD card already registered", root); return; }
            if (File.Exists(Path.Combine(root, CardRegistry.Marker))) throw new IOException("Unknown marker exists. Remove it manually only if you own this card.");
            using var archive = new Archive(settings.Destination);
            status = "Verifying SD card against camera history";
            bool verified = false;
            foreach (var path in CardRegistry.MediaFiles(root))
            {
                token.ThrowIfCancellationRequested();
                if (archive.WasSeenOnCamera(path)) { verified = true; break; }
            }
            if (!verified) throw new IOException("No file matching a previous camera import. Sync through the camera first.");
            CardRegistry.EnrollDrive(root, CardRegistry.NewId());
            Notify("SD card registered", root + " will sync automatically when enabled.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) { TryLog(e); Notify("SD registration failed", e.Message, ToolTipIcon.Error); }
    }

    private void Process(Archive archive, MediaItem item, string? card, bool camera, bool force)
    {
        token.ThrowIfCancellationRequested();
        status = $"Importing {progress.Processed + 1}/{progress.Total}: {item.Name}";
        progress = progress with { File = item.Name };
        try
        {
            bool added = archive.Import(item.Name, item.Size, item.Modified, item.Download, token,
                card, item.RelativePath, camera, force);
            progress = added ? progress with { Added = progress.Added + 1 } : progress with { Skipped = progress.Skipped + 1 };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception e) { progress = progress with { Errors = progress.Errors + 1 }; TryLog(e); }
        progress = progress with { Processed = progress.Processed + 1 };
    }
}

internal sealed record SyncNotice(string Title, string Message, ToolTipIcon Icon);
