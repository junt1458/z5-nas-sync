using System.Diagnostics;
using System.Drawing;
using System.Text.Json;

namespace CameraSync;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, @"Local\CameraSync", out bool first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        using var app = new TrayApp();
        Application.Run(app);
    }
}

internal sealed record Settings(string Destination = "", string CameraName = "Z 5", bool AutoSync = true)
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

    public TrayApp()
    {
        Directory.CreateDirectory(Settings.DataDirectory);
        worker = new SyncWorker(() => Interlocked.Exchange(ref request, 0), stop.Token);
        var menu = new ContextMenuStrip();
        statusItem = new ToolStripMenuItem("Starting…") { Enabled = false };
        menu.Items.Add(statusItem);
        menu.Items.Add("Settings…", null, (_, _) => EditSettings());
        menu.Items.Add("Sync now", null, (_, _) => Interlocked.Exchange(ref request, 1));
        menu.Items.Add("Inspect camera (read only)", null, (_, _) => Interlocked.Exchange(ref request, 2));
        menu.Items.Add("Open logs", null, (_, _) => Process.Start(new ProcessStartInfo(Settings.DataDirectory) { UseShellExecute = true }));
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        icon = new NotifyIcon { Icon = SystemIcons.Application, Text = "Camera Sync", ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += (_, _) => EditSettings();
        uiTimer = new System.Windows.Forms.Timer { Interval = 500 };
        uiTimer.Tick += (_, _) =>
        {
            string status = worker.Status;
            statusItem.Text = status;
            icon.Text = ("Camera Sync: " + status)[..Math.Min(63, ("Camera Sync: " + status).Length)];
        };
        uiTimer.Start();
        thread = new Thread(worker.Run) { IsBackground = true, Name = "WPD importer" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void EditSettings()
    {
        Settings current;
        try { current = Settings.Load(); }
        catch (Exception e) { MessageBox.Show(e.Message, "Invalid settings"); return; }
        using var form = new Form { Text = "Camera Sync settings", Width = 560, Height = 240, StartPosition = FormStartPosition.CenterScreen };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4, Padding = new Padding(12) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var destination = new TextBox { Text = current.Destination, Dock = DockStyle.Fill };
        var camera = new TextBox { Text = current.CameraName, Dock = DockStyle.Fill };
        var automatic = new CheckBox { Text = "Automatically sync on connection", Checked = current.AutoSync, AutoSize = true };
        var save = new Button { Text = "Save", DialogResult = DialogResult.OK, AutoSize = true };
        layout.Controls.Add(new Label { Text = "NAS path", AutoSize = true }, 0, 0);
        layout.Controls.Add(destination, 1, 0);
        layout.Controls.Add(new Label { Text = "Camera name", AutoSize = true }, 0, 1);
        layout.Controls.Add(camera, 1, 1);
        layout.Controls.Add(automatic, 1, 2);
        layout.Controls.Add(save, 1, 3);
        form.Controls.Add(layout);
        form.AcceptButton = save;
        if (form.ShowDialog() != DialogResult.OK) return;
        try
        {
            if (string.IsNullOrWhiteSpace(camera.Text)) throw new ArgumentException("Camera name must not be empty.");
            if (destination.Text.Trim().Length > 0 && !Path.IsPathFullyQualified(destination.Text.Trim()))
                throw new ArgumentException("Use an absolute drive or UNC path.");
            new Settings(destination.Text.Trim(), camera.Text.Trim(), automatic.Checked).Save();
            Interlocked.Exchange(ref request, automatic.Checked ? 1 : 2);
        }
        catch (Exception e) { MessageBox.Show(e.Message, "Could not save settings"); }
    }

    protected override void ExitThreadCore()
    {
        stop.Cancel();
        uiTimer.Stop();
        icon.Visible = false;
        icon.Dispose();
        // The WPD call itself may be blocking; the worker is a background thread.
        base.ExitThreadCore();
    }
}
