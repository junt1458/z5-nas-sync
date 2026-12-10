using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace CameraSync;

internal sealed record SyncProgress(string Source = "", string Phase = "Idle", int Total = 0, int Processed = 0,
    int Added = 0, int Skipped = 0, int Errors = 0, string File = "");
internal sealed record RunHistory(DateTimeOffset Started, DateTimeOffset Finished, string Source, string Result,
    int Total, int Processed, int Added, int Skipped, int Errors, string Detail);

internal static class History
{
    private static readonly object Gate = new();
    private static string PathName => Path.Combine(Settings.DataDirectory, "runs.jsonl");
    public static void Add(RunHistory entry)
    {
        lock (Gate) File.AppendAllText(PathName, JsonSerializer.Serialize(entry) + Environment.NewLine);
    }
    public static RunHistory[] Recent()
    {
        lock (Gate)
        {
            if (!File.Exists(PathName)) return [];
            var entries = new Queue<RunHistory>();
            foreach (var line in File.ReadLines(PathName))
            {
                try
                {
                    if (JsonSerializer.Deserialize<RunHistory>(line) is { } entry)
                    {
                        entries.Enqueue(entry);
                        if (entries.Count > 200) entries.Dequeue();
                    }
                }
                catch (JsonException) { }
            }
            return entries.Reverse().ToArray();
        }
    }
}

internal sealed record Capacity(long FolderBytes, ulong FreeBytes, ulong TotalBytes);
internal static class NasCapacity
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available,
        out ulong total, out ulong free);

    public static Capacity Read(string path, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path))
            throw new IOException("NAS destination is unavailable.");
        if (!GetDiskFreeSpaceEx(Path.TrimEndingDirectorySeparator(path) + "\\", out var available, out var total, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        long bytes = 0;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                token.ThrowIfCancellationRequested();
                var info = new FileInfo(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
                    bytes = checked(bytes + info.Length);
            }
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0 ||
                    Path.GetFileName(child).Equals(".camera-sync-staging", StringComparison.OrdinalIgnoreCase)) continue;
                pending.Push(child);
            }
        }
        return new Capacity(bytes, available, total);
    }
}

internal sealed class Dashboard : Form
{
    private readonly SyncWorker worker;
    private readonly Label state = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    private readonly ProgressBar progress = new() { Dock = DockStyle.Fill };
    private readonly Label capacity = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    private readonly DataGridView history = new() { Dock = DockStyle.Fill, ReadOnly = true, AutoGenerateColumns = true,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells };
    private readonly Button refresh = new() { Text = "Refresh NAS capacity", AutoSize = true };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 500 };
    private readonly CancellationTokenSource stop = new();
    private long lastHistoryVersion = -1;
    public Dashboard(SyncWorker worker)
    {
        this.worker = worker;
        Icon = Program.AppIcon;
        Text = "Camera Sync — Dashboard"; Width = 1000; Height = 580;
        StartPosition = FormStartPosition.CenterScreen;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(12) };
        foreach (int h in new[] { 54, 24, 42, 34, 24 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(state, 0, 0); layout.Controls.Add(progress, 0, 1);
        layout.Controls.Add(capacity, 0, 2); layout.Controls.Add(refresh, 0, 3);
        layout.Controls.Add(new Label { Text = "Recent sync attempts (latest 200)", Dock = DockStyle.Fill }, 0, 4);
        layout.Controls.Add(history, 0, 5); Controls.Add(layout);
        timer.Tick += (_, _) => UpdateProgress();
        refresh.Click += async (_, _) => await RefreshCapacity();
        Shown += async (_, _) => { timer.Start(); UpdateProgress(); await RefreshCapacity(); };
        FormClosed += (_, _) => { timer.Stop(); timer.Dispose(); stop.Cancel(); };
    }

    private void UpdateProgress()
    {
        var p = worker.Progress;
        state.Text = $"{worker.Status} | {p.Source} | {p.Phase}\r\n{p.Processed}/{p.Total} files — {p.Added} new, {p.Skipped} skipped, {p.Errors} errors | {p.File}";
        progress.Style = p.Phase == "Scanning" ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
        progress.Maximum = Math.Max(1, p.Total);
        progress.Value = Math.Clamp(p.Processed, 0, progress.Maximum);
        if (lastHistoryVersion != worker.HistoryVersion)
        {
            lastHistoryVersion = worker.HistoryVersion;
            try { history.DataSource = History.Recent(); }
            catch (Exception e) { state.Text += " | History unavailable: " + e.Message; }
        }
    }

    private static string Format(ulong value) => $"{value / 1073741824.0:N2} GiB";
    private async Task RefreshCapacity()
    {
        refresh.Enabled = false;
        capacity.Text = "Calculating archive folder usage and NAS free space…";
        try
        {
            var path = Settings.Load().Destination;
            var result = await Task.Run(() => NasCapacity.Read(path, stop.Token), stop.Token);
            if (!IsDisposed)
                capacity.Text = $"Archive folder: {Format((ulong)result.FolderBytes)} used | NAS available: {Format(result.FreeBytes)} / {Format(result.TotalBytes)}";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (!IsDisposed) capacity.Text = "Capacity unavailable: " + e.Message; }
        finally { if (!IsDisposed) refresh.Enabled = true; }
    }
}
