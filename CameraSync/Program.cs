using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using Microsoft.Win32;

namespace CameraSync;

internal static class Program
{
    private static readonly Lazy<Icon> IconResource = new(() => Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application);
    internal static Icon AppIcon => IconResource.Value;

    [STAThread]
    static int Main(string[] args)
    {
        using var mutex = new Mutex(true, @"Local\CameraSync", out bool first);
        if (!first) return args.Contains("--configure-startup") ? 1 : 0;
        if (args.Contains("--configure-startup"))
        {
            try { TrayApp.ApplyStartup(Settings.Load().StartWithWindows); return 0; }
            catch (Exception e)
            {
                try { Directory.CreateDirectory(Settings.DataDirectory); SyncWorker.Log("Startup registration: " + e); } catch { }
                return 1;
            }
        }
        ApplicationConfiguration.Initialize();
        using var app = new TrayApp();
        Application.Run(app);
        return 0;
    }
}

internal sealed record Settings(string Destination = "", string CameraName = "Z 5", bool AutoSync = true, bool StartWithWindows = true)
{
    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CameraSync");
    public static string ConfigPath => Path.Combine(DataDirectory, "settings.json");
    public static string LogPath => Path.Combine(DataDirectory, "camera-sync.log");

    public static Settings Load() => File.Exists(ConfigPath)
        ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigPath)) ?? new()
        : new();

    public void Save()
    {
        Directory.CreateDirectory(DataDirectory);
        var temporary = ConfigPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, ConfigPath, true);
    }
}

internal sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon icon;
    private readonly ToolStripMenuItem statusItem;
    private readonly System.Windows.Forms.Timer uiTimer;
    private readonly SyncWorker worker;
    private readonly Thread thread;
    private readonly CancellationTokenSource stop = new();
    private int request;
    private long nextNoticeAt;
    private Dashboard? dashboard;

    public TrayApp()
    {
        Directory.CreateDirectory(Settings.DataDirectory);
        worker = new SyncWorker(() => Interlocked.Exchange(ref request, 0), stop.Token);
        var menu = new ContextMenuStrip();
        statusItem = new ToolStripMenuItem("Starting…") { Enabled = false };
        menu.Items.Add(statusItem);
        menu.Items.Add("Dashboard…", null, (_, _) => ShowDashboard());
        menu.Items.Add("Settings…", null, (_, _) => EditSettings());
        menu.Items.Add("Sync now", null, (_, _) => Interlocked.Exchange(ref request, 1));
        menu.Items.Add("Verify and sync (read all source files)", null, (_, _) => Interlocked.Exchange(ref request, 4));
        menu.Items.Add("Register SD card…", null, (_, _) => RegisterCard());
        menu.Items.Add("Inspect camera (read only)", null, (_, _) => Interlocked.Exchange(ref request, 2));
        menu.Items.Add("Open logs", null, (_, _) => Process.Start(new ProcessStartInfo(Settings.DataDirectory) { UseShellExecute = true }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add($"Version {Application.ProductVersion.Split('+')[0]}").Enabled = false;
        menu.Items.Add("Check for updates…", null, (_, _) => OpenUpdates());
        menu.Items.Add("Exit", null, (_, _) =>
        {
            if (worker.Progress.Phase is "Scanning" or "Importing" &&
                MessageBox.Show("A sync is in progress. Wait for completion before updating. Exit anyway?",
                    "Camera Sync", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            ExitThread();
        });
        icon = new NotifyIcon { Icon = Program.AppIcon, Text = "Camera Sync", ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += (_, _) => ShowDashboard();
        uiTimer = new System.Windows.Forms.Timer { Interval = 500 };
        uiTimer.Tick += (_, _) =>
        {
            string status = worker.Status;
            statusItem.Text = status;
            icon.Text = ("Camera Sync: " + status)[..Math.Min(63, ("Camera Sync: " + status).Length)];
            // Display on the UI thread and space balloons so quick jobs do not immediately replace the start notice.
            if (Environment.TickCount64 >= nextNoticeAt && worker.Notices.TryDequeue(out var notice))
            {
                icon.ShowBalloonTip(4000, notice.Title, notice.Message, notice.Icon);
                nextNoticeAt = Environment.TickCount64 + 4500;
            }
        };
        ApplyStartupOnLaunch();
        uiTimer.Start();
        thread = new Thread(worker.Run) { IsBackground = true, Name = "WPD importer" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static void OpenUpdates()
    {
        try { Process.Start(new ProcessStartInfo("https://github.com/junt1458/z5-nas-sync/releases/latest") { UseShellExecute = true }); }
        catch (Exception e) { MessageBox.Show(e.Message, "Could not open updates"); }
    }

    private void ShowDashboard()
    {
        if (dashboard == null || dashboard.IsDisposed)
        {
            dashboard = new Dashboard(worker);
            dashboard.Show();
        }
        else { dashboard.WindowState = FormWindowState.Normal; dashboard.Activate(); }
    }

    private void RegisterCard()
    {
        using var form = new Form { Text = "Register SD card", Icon = Program.AppIcon, Width = 490, Height = 220,
            StartPosition = FormStartPosition.CenterScreen };
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(12) };
        var drives = CardRegistry.Drives().Select(d => d.RootDirectory.FullName).ToArray();
        var choice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 380 };
        choice.Items.AddRange(drives);
        if (choice.Items.Count > 0) choice.SelectedIndex = 0;
        var ok = new Button { Text = "Verify and register", AutoSize = true, DialogResult = DialogResult.OK, Enabled = drives.Length > 0 };
        layout.Controls.Add(new Label { Text = "Select a removable SD card previously synced through the camera.\r\nA matching camera file is required; CAMSYNC.ID will be written.", AutoSize = true });
        layout.Controls.Add(choice); layout.Controls.Add(ok);
        form.Controls.Add(layout); form.AcceptButton = ok;
        if (form.ShowDialog() == DialogResult.OK && choice.SelectedItem is string root)
            worker.EnrollmentRequests.Enqueue(root);
    }

    private void EditSettings()
    {
        Settings current;
        try { current = Settings.Load(); }
        catch (Exception e) { MessageBox.Show(e.Message, "Invalid settings"); return; }
        using var form = new Form { Text = "Camera Sync settings", Icon = Program.AppIcon, Width = 560, Height = 280, StartPosition = FormStartPosition.CenterScreen };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, Padding = new Padding(12) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var destination = new TextBox { Text = current.Destination, Dock = DockStyle.Fill };
        var camera = new TextBox { Text = current.CameraName, Dock = DockStyle.Fill };
        var automatic = new CheckBox { Text = "Automatically sync on connection", Checked = current.AutoSync, AutoSize = true };
        var startup = new CheckBox { Text = "Start Camera Sync when I sign in", Checked = current.StartWithWindows, AutoSize = true };
        var save = new Button { Text = "Save", DialogResult = DialogResult.OK, AutoSize = true };
        layout.Controls.Add(new Label { Text = "NAS path", AutoSize = true }, 0, 0);
        layout.Controls.Add(destination, 1, 0);
        layout.Controls.Add(new Label { Text = "Camera name", AutoSize = true }, 0, 1);
        layout.Controls.Add(camera, 1, 1);
        layout.Controls.Add(automatic, 1, 2);
        layout.Controls.Add(startup, 1, 3);
        layout.Controls.Add(save, 1, 4);
        form.Controls.Add(layout);
        form.AcceptButton = save;
        if (form.ShowDialog() != DialogResult.OK) return;
        try
        {
            if (string.IsNullOrWhiteSpace(camera.Text)) throw new ArgumentException("Camera name must not be empty.");
            if (destination.Text.Trim().Length > 0 && !Path.IsPathFullyQualified(destination.Text.Trim()))
                throw new ArgumentException("Use an absolute drive or UNC path.");
            var updated = new Settings(destination.Text.Trim(), camera.Text.Trim(), automatic.Checked, startup.Checked);
            updated.Save();
            if (updated.Destination != current.Destination || updated.CameraName != current.CameraName ||
                updated.AutoSync != current.AutoSync)
                Interlocked.Exchange(ref request, 3);
            ApplyStartup(updated.StartWithWindows);
        }
        catch (Exception e) { MessageBox.Show(e.Message, "Could not save settings"); }
    }

    private void ApplyStartupOnLaunch()
    {
        try { ApplyStartup(Settings.Load().StartWithWindows); }
        catch (Exception e)
        {
            try { SyncWorker.Log("Startup registration: " + e); } catch { }
            worker.Notices.Enqueue(new SyncNotice("Startup registration failed",
                "Check Settings and logs; automatic launch may not work.", ToolTipIcon.Error));
        }
    }

    internal static void ApplyStartup(bool enabled)
    {
        const string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string valueName = "CameraSync";
        if (!enabled)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
            existing?.DeleteValue(valueName, throwOnMissingValue: false);
            return;
        }

        // Register the application host, never dotnet.exe or an unquoted path.
        string executable = Path.Combine(AppContext.BaseDirectory, "CameraSync.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException("Run CameraSync.exe from a stable installation directory.", executable);
        string command = "\"" + executable + "\"";
        if (command.Length > 260)
            throw new IOException("Camera Sync installation path is too long for Windows startup registration.");
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true)
            ?? throw new IOException("Cannot open the current user's startup registry key.");
        if (!string.Equals(key.GetValue(valueName) as string, command, StringComparison.OrdinalIgnoreCase))
            key.SetValue(valueName, command, RegistryValueKind.String);
    }

    protected override void ExitThreadCore()
    {
        stop.Cancel();
        dashboard?.Close();
        uiTimer.Stop();
        icon.Visible = false;
        icon.Dispose();
        // The WPD call itself may be blocking; the worker is a background thread.
        base.ExitThreadCore();
    }
}
