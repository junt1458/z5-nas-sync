using MediaDevices;
using System.Text;
using System.Runtime.InteropServices;

namespace CameraSync;

internal static class CardRegistry
{
    public const string Marker = "CAMSYNC.ID";
    private static string RegistryDirectory => Path.Combine(Settings.DataDirectory, "cards");
    private static string? Parse(string? value) => Guid.TryParseExact(value?.Trim(), "N", out var id) ? id.ToString("N") : null;
    private static bool Trusted(string id) => File.Exists(Path.Combine(RegistryDirectory, id));
    private static void Trust(string id)
    {
        Directory.CreateDirectory(RegistryDirectory);
        using var file = new FileStream(Path.Combine(RegistryDirectory, id), FileMode.CreateNew);
    }
    public static string NewId() => Guid.NewGuid().ToString("N");

    public static string? ReadDrive(string root)
    {
        var path = Path.Combine(root, Marker);
        if (!File.Exists(path) || new FileInfo(path).Length > 64) return null;
        var id = Parse(File.ReadAllText(path));
        return id != null && Trusted(id) ? id : null;
    }

    public static string? ReadCamera(MediaDevice device, string root, out bool markerExists)
    {
        var path = root.TrimEnd('\\', '/') + "\\" + Marker;
        markerExists = device.FileExists(path);
        if (!markerExists) return null;
        if (device.GetFileInfo(path).Length > 64) return null;
        using var bytes = new MemoryStream();
        device.DownloadFile(path, bytes);
        var id = Parse(Encoding.ASCII.GetString(bytes.ToArray()));
        return id != null && Trusted(id) ? id : null;
    }

    public static void EnrollCamera(MediaDevice device, string root, string id)
    {
        var path = root.TrimEnd('\\', '/') + "\\" + Marker;
        if (device.FileExists(path)) throw new IOException("Card marker already exists.");
        using var content = new MemoryStream(Encoding.ASCII.GetBytes(id));
        device.UploadFile(content, path);
        using var verify = new MemoryStream();
        device.DownloadFile(path, verify);
        if (Parse(Encoding.ASCII.GetString(verify.ToArray())) != id)
            throw new IOException("Card marker verification failed.");
        Trust(id);
    }

    public static void EnrollDrive(string root, string id)
    {
        var path = Path.Combine(root, Marker);
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Encoding.ASCII.GetBytes(id));
            file.Flush(true);
        }
        Trust(id);
    }

    public static string SourcePath(string root, string fullPath) =>
        fullPath[root.Length..].TrimStart('\\', '/').Replace('/', '\\').ToUpperInvariant();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(string root, StringBuilder? volumeName, uint volumeNameSize,
        out uint serial, out uint maxComponentLength, out uint flags, StringBuilder? fileSystem, uint fileSystemSize);

    public static bool IsNikonZ5Volume(string label) =>
        string.Equals(label.Trim(), "NIKON Z 5", StringComparison.OrdinalIgnoreCase);

    // Windows can expose a removable disk through WPD as well as a drive letter.
    // Match the actual USB Nikon device, not a filesystem/volume proxy.
    public static bool IsCameraDevice(string? id, string? name, string filter)
    {
        static string Normalize(string value) => string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();
        var match = Normalize(filter);
        if (match.Length == 0 || !Normalize(name ?? "").Contains(match)) return false;
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (id.Contains("WPDBUSENUM", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("USBSTOR", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("STORAGE#", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("SCSI#", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("VOLUME#", StringComparison.OrdinalIgnoreCase)) return false;
        if (match is "Z5" or "NIKONZ5")
            return id.Contains("VID_04B0", StringComparison.OrdinalIgnoreCase);
        return true;
    }

    public static string? ReaderIdentity(DriveInfo drive)
    {
        string root = drive.RootDirectory.FullName;
        string? marker = ReadDrive(root);
        if (marker == null && !IsNikonZ5Volume(drive.VolumeLabel)) return null;
        if (!GetVolumeInformation(root, null, 0, out uint serial, out _, out _, null, 0))
            throw new IOException($"Cannot identify removable volume {root}.");
        return $"{serial:X8}|{marker ?? "nikon-label"}";
    }

    public static IEnumerable<DriveInfo> Drives()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            bool ready;
            try { ready = drive.DriveType == DriveType.Removable && drive.IsReady; }
            catch (IOException) { ready = false; }
            if (ready) yield return drive;
        }
    }

    public static IEnumerable<string> MediaFiles(string root)
    {
        var dcim = Path.Combine(root, "DCIM");
        if (!Directory.Exists(dcim)) yield break;
        foreach (var path in Directory.EnumerateFiles(dcim, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }))
            if (Archive.IsMedia(path)) yield return path;
    }
}
