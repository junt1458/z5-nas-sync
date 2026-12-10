namespace CameraSync;

internal static class SourceDetection
{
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

}
