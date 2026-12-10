namespace CameraSync;

internal static class Settings
{
    public static string DataDirectory { get; set; } = "";
}
internal static class SyncWorker
{
    public static void Log(string message) => Console.WriteLine(message);
}
internal static class Program
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    // Synthetic TIFF/EXIF with the observed Nikon Z5 MakerNote layout; no user photos.
    static byte[] Fixture(bool jpeg, byte card)
    {
        var t = new byte[512];
        void U16(int p, ushort v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(t.AsSpan(p, 2), v);
        void U32(int p, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(t.AsSpan(p, 4), v);
        void Entry(int p, ushort tag, ushort type, uint count, uint value)
        {
            U16(p, tag); U16(p+2, type); U32(p+4, count); U32(p+8, value);
        }
        "II"u8.CopyTo(t); U16(2,42); U32(4,8); U16(8,3);
        Entry(10,0x010f,2,18,64); Entry(22,0x0110,2,10,84); Entry(34,0x8769,4,1,100);
        "NIKON CORPORATION\0"u8.CopyTo(t.AsSpan(64));
        "NIKON Z 5\0"u8.CopyTo(t.AsSpan(84));
        U16(100,1); Entry(102,0x927c,7,220,128);
        "Nikon\0\u0002\u0011\0\0"u8.CopyTo(t.AsSpan(128));
        "II"u8.CopyTo(t.AsSpan(138)); U16(140,42); U32(142,8); U16(146,1);
        Entry(148,0x00b8,7,172,26);
        "0100"u8.CopyTo(t.AsSpan(164)); t[168]=card; t[170]=100; t[172]=145;
        if (!jpeg) return t;
        var result = new byte[t.Length + 14];
        result[0]=0xff; result[1]=0xd8; result[2]=0xff; result[3]=0xe1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4,2), (ushort)(t.Length+8));
        "Exif\0\0"u8.CopyTo(result.AsSpan(6));
        t.CopyTo(result,12); result[^2]=0xff; result[^1]=0xd9;
        return result;
    }

    static void Main()
    {
        Check(SourceDetection.IsNikonZ5Volume("NIKON Z 5"), "formatted Nikon SD label");
        Check(!SourceDetection.IsNikonZ5Volume("NIKON Z 50"), "other model must not match");
        Check(SourceDetection.IsCameraDevice(@"\\?\usb#vid_04b0&pid_1234#camera", "NIKON Z 5", "Z 5"), "actual Nikon USB camera");
        Check(!SourceDetection.IsCameraDevice(@"\\?\swd#wpdbusenum#volume", "NIKON Z 5", "Z 5"), "WPD storage proxy must not scan as camera");
        Check(!SourceDetection.IsCameraDevice(@"\\?\usbstor#disk", "NIKON Z 5", "Z 5"), "mass storage must not scan as camera");
        Check(!SourceDetection.IsCameraDevice(@"\\?\usb#vid_1234&pid_5678", "NIKON Z 5", "Z 5"), "unrelated USB reader must not scan as Nikon camera");
        var work = Path.Combine(Path.GetTempPath(), "camera-sync-test-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(work, "nas");
        Settings.DataDirectory = Path.Combine(work, "data");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Settings.DataDirectory);
        try
        {
            byte[] raw = [1, 2, 3, 4], different = [4, 3, 2, 1], jpg = [5, 6, 7];
            var date = new DateTime(2026, 12, 10, 12, 0, 0);
            int reads = 0;
            bool Put(Archive a, string card, string name, byte[] bytes, DateTime modified, bool force = false)
                => a.Import(name, bytes.Length, modified, stream => { reads++; stream.Write(bytes); },
                    CancellationToken.None, card, "DCIM/" + name, true, force);
            int Count() => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count(Archive.IsMedia);
            using (var a = new Archive(root))
            {
                Check(Put(a, "slot1", "DSC_0001.NEF", raw, date), "first copy must import");
                Check(!Put(a, "slot2", "DSC_0001.NEF", raw, date.AddDays(1)), "identical second card must skip despite different date");
                Check(Count() == 1, "one NAS file for both cards");
                Check(Put(a, "slot2", "DSC_0001.NEF", different, date), "same name and size but different content must survive");
                Check(Put(a, "slot1", "DSC_0001.JPG", jpg, date), "RAW/JPEG pair must survive");
                Check(Count() == 3, "different content preserved");
                var before = reads;
                Check(!Put(a, "slot1", "DSC_0001.NEF", raw, date), "cached first card should skip");
                Check(reads == before, "cache must skip source reads");
                Check(!Put(a, "slot1", "DSC_0001.NEF", raw, date, true), "forced verification must deduplicate");
                Check(reads == before + 1, "force must read source");
            }
            // Simulate manual relocation and lost history: same content is no longer at its original path.
            var original = Path.Combine(root, "2026", "2026-12-10", "DSC_0001.NEF");
            var moved = Path.Combine(root, "manual", "renamed.NEF");
            Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
            File.Move(original, moved);
            using (var a = new Archive(root))
            {
                Check(!Put(a, "slot2", "DSC_0001.NEF", raw, date.AddDays(2)), "moved archive file must dedup");
                Check(Count() == 3, "no duplicate after move");
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(Path.Combine(Settings.DataDirectory, "history.sqlite3"));
            using (var a = new Archive(root))
            {
                Check(!Put(a, "slot1", "DSC_0001.NEF", raw, date), "existing archive without DB must dedup");
                Check(Count() == 3, "no duplicate after DB loss");
                File.Delete(moved);
                Check(Put(a, "slot1", "DSC_0001.NEF", raw, date), "deleted archive must be restored");
                Check(Count() == 3, "restored original");
            }
            using (var a = new Archive(root))
            {
                foreach (bool jpeg in new[] { false, true })
                {
                    string ext = jpeg ? ".JPG" : ".NEF";
                    var first = Fixture(jpeg, 0);
                    var second = Fixture(jpeg, 1);
                    var h = NikonBackupHash.Compute(first, ext);
                    Check(h != null && h == NikonBackupHash.Compute(second, ext), "Nikon slot field must normalize");
                    Check(Put(a, "slot1", "DSC_0145"+ext, first, date), "first Nikon backup must import");
                    Check(!Put(a, "slot2", "DSC_0145"+ext, second, date), "second Nikon backup must skip");
                    var before = reads;
                    Check(!Put(a, "slot2", "DSC_0145"+ext, second, date), "Nikon backup cache must skip");
                    Check(reads == before, "Nikon backup cache must reference retained raw hash");
                    second[jpeg ? 512 : 500] = 99;
                    Check(h != NikonBackupHash.Compute(second, ext), "non-slot changes must not normalize");
                    Check(Put(a, "slot2", "DSC_0145"+ext, second, date, true), "different image must import");
                    Check(NikonBackupHash.Compute(Fixture(jpeg, 2), ext) == null, "unknown slot value must fail closed");
                    Check(first[jpeg ? 180 : 168] == 0, "original not modified");
                }
            }
            Console.WriteLine("All archive dedup regression tests passed.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(work, true);
        }
    }
}
