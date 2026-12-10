using MediaDevices;
using System.Collections.Concurrent;
using System.Globalization;

namespace CameraSync;

internal sealed class SyncWorker(Func<int> takeRequest, CancellationToken token)
{
    private volatile string status = "Waiting for camera";
    public string Status => status;
    public ConcurrentQueue<SyncNotice> Notices { get; } = new();

    private void Notify(string title, string message, ToolTipIcon icon = ToolTipIcon.Info) =>
        Notices.Enqueue(new SyncNotice(title, message, icon));

    internal static void Log(string message)
    {
        File.AppendAllText(Settings.LogPath, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
    }

    private static string Normalize(string value) =>
        string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    public void Run()
    {
        bool completed = false;
        bool started = false;
        bool errorNotified = false;
        bool detectionErrorNotified = false;
        bool? inspectionMode = null;
        int pendingMode = 0;
        int totalAdded = 0;
        DateTime retryAfter = DateTime.MinValue;

        void ResetSession()
        {
            completed = false;
            started = false;
            errorNotified = false;
            inspectionMode = null;
            totalAdded = 0;
            retryAfter = DateTime.MinValue;
        }

        while (!token.IsCancellationRequested)
        {
            MediaDevice[] devices = [];
            try
            {
                int manual = takeRequest();
                if (manual != 0)
                {
                    ResetSession();
                    pendingMode = manual == 3 ? 0 : manual;
                }

                var settings = Settings.Load();
                devices = MediaDevice.GetDevices().ToArray();
                var match = Normalize(settings.CameraName);
                if (match.Length == 0) throw new InvalidOperationException("Camera name is empty.");
                var matching = devices.Where(d => Normalize(d.FriendlyName ?? "").Contains(match)).ToArray();
                detectionErrorNotified = false;

                if (matching.Length == 0)
                {
                    // Keep a manual request made before connection, but end a disconnected session.
                    if (started || completed) pendingMode = 0;
                    ResetSession();
                    status = "Waiting for camera";
                }
                else if (matching.Length > 1)
                {
                    status = "Multiple matching cameras; disconnect extras";
                }
                else if (!completed && DateTime.UtcNow >= retryAfter)
                {
                    if (pendingMode == 0 && !settings.AutoSync && !started)
                    {
                        status = "Camera connected; auto-sync disabled";
                    }
                    else
                    {
                        // Once an inspection starts, retries must never switch it into a write.
                        bool inspect = inspectionMode ?? (pendingMode == 2 || string.IsNullOrWhiteSpace(settings.Destination));
                        inspectionMode = inspect;
                        if (!started)
                        {
                            started = true;
                            if (!inspect)
                                Notify("Sync started", $"{matching[0].FriendlyName}: importing to NAS.");
                        }

                        try
                        {
                            var result = Import(matching[0], settings, inspect, () => totalAdded++);
                            completed = true;
                            pendingMode = 0;
                            if (!inspect)
                                Notify("Sync completed", $"{totalAdded} new files imported. {result.Skipped} duplicates in the final scan. {result.Roots} storage roots.");
                            else
                                Notify("Inspection completed", $"{result.Roots} storage roots; {result.Found} media files. See logs for details.");
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception e)
                        {
                            status = "Error; retrying in 30 seconds";
                            retryAfter = DateTime.UtcNow.AddSeconds(30);
                            TryLog(e);
                            if (!errorNotified)
                            {
                                Notify(inspect ? "Inspection error" : "Sync error",
                                    "See logs. Retrying while the camera remains connected.", ToolTipIcon.Error);
                                errorNotified = true;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                status = "Error; see logs";
                TryLog(e);
                if (!detectionErrorNotified)
                {
                    Notify("Camera detection error", "See logs for details.", ToolTipIcon.Error);
                    detectionErrorNotified = true;
                }
            }
            finally
            {
                foreach (var device in devices)
                    try { device.Dispose(); } catch { }
            }
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        }
    }

    private static void TryLog(Exception error)
    {
        try { Log(error.ToString()); } catch { /* log unavailable */ }
    }

    private sealed record ImportResult(int Roots, int Found, int Skipped);

    private ImportResult Import(MediaDevice device, Settings settings, bool inspect, Action onAdded)
    {
        status = inspect ? "Inspecting camera" : "Connecting";
        Log($"Device: {device.FriendlyName}; inspect={inspect}");
        device.Connect();
        try
        {
            using var archive = inspect ? null : new Archive(settings.Destination);
            var roots = device.GetDirectories(@"\").ToArray();
            if (roots.Length == 0) throw new IOException("No camera storage is visible.");
            int added = 0, skipped = 0, found = 0, errors = 0;
            foreach (var root in roots)
            {
                token.ThrowIfCancellationRequested();
                Log($"Storage root: {root}");
                try
                {
                    var directory = device.GetDirectoryInfo(root);
                    foreach (var file in directory.EnumerateFiles("*.*", SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Archive.IsMedia(file.Name)) continue;
                        found++;
                        try
                        {
                            long size = checked((long)file.Length);
                            DateTime modified = Convert.ToDateTime(file.LastWriteTime, CultureInfo.InvariantCulture);
                            if (inspect)
                            {
                                Log($"Storage={root} | {file.FullName} | {size} bytes | {modified:O}");
                                continue;
                            }
                            status = $"Importing {found}: {file.Name}";
                            bool copied = archive!.Import(file.Name, size, modified, output =>
                            {
                                device.DownloadFile(file.FullName, output);
                            }, token);
                            if (copied) { added++; onAdded(); } else skipped++;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception e) { errors++; Log($"File {file.FullName}: {e}"); }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { errors++; Log($"Storage {root}: {e}"); }
            }
            string summary = $"{roots.Length} roots, {found} files, {added} new, {skipped} duplicate, {errors} errors";
            Log(summary);
            if (errors > 0) throw new IOException(summary);
            status = inspect ? $"Inspect: {roots.Length} roots, {found} files" : $"Done: {added} new, {skipped} duplicate";
            return new ImportResult(roots.Length, found, skipped);
        }
        finally { device.Disconnect(); }
    }
}

internal sealed record SyncNotice(string Title, string Message, ToolTipIcon Icon);
