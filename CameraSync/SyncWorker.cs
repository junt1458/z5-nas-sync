using MediaDevices;
using System.Globalization;

namespace CameraSync;

internal sealed class SyncWorker(Func<int> takeRequest, CancellationToken token)
{
    private volatile string status = "Waiting for camera";
    public string Status => status;

    internal static void Log(string message)
    {
        File.AppendAllText(Settings.LogPath, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
    }

    private static string Normalize(string value) =>
        string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    public void Run()
    {
        bool completed = false;
        int pendingMode = 0;
        DateTime retryAfter = DateTime.MinValue;
        while (!token.IsCancellationRequested)
        {
            MediaDevice[] devices = [];
            try
            {
                var settings = Settings.Load();
                int manual = takeRequest();
                if (manual != 0) { pendingMode = manual; completed = false; retryAfter = DateTime.MinValue; }
                devices = MediaDevice.GetDevices().ToArray();
                var match = Normalize(settings.CameraName);
                if (match.Length == 0) throw new InvalidOperationException("Camera name is empty.");
                var matching = devices.Where(d => Normalize(d.FriendlyName ?? "").Contains(match)).ToArray();
                if (matching.Length == 0)
                {
                    completed = false;
                    status = "Waiting for camera";
                    if (manual == 0 && pendingMode != 2) pendingMode = 0;
                }
                else if (matching.Length > 1)
                    status = "Multiple matching cameras; disconnect extras";
                else if (!completed && DateTime.UtcNow >= retryAfter)
                {
                    bool inspect = pendingMode == 2 || string.IsNullOrWhiteSpace(settings.Destination)
                        || (!settings.AutoSync && pendingMode != 1);
                    // Retain the requested mode across retries, including read-only inspection.
                    pendingMode = inspect ? 2 : 1;
                    try
                    {
                        Import(matching[0], settings, inspect);
                        completed = true;
                        pendingMode = 0;
                    }
                    catch
                    {
                        retryAfter = DateTime.UtcNow.AddSeconds(30);
                        throw;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                status = "Error; see logs";
                try { Log(e.ToString()); } catch { /* log unavailable */ }
            }
            finally
            {
                foreach (var device in devices)
                    try { device.Dispose(); } catch { }
            }
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        }
    }

    private void Import(MediaDevice device, Settings settings, bool inspect)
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
                            if (copied) added++; else skipped++;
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
        }
        finally { device.Disconnect(); }
    }
}
