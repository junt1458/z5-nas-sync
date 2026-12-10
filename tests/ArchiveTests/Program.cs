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

    static void Main()
    {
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
            Console.WriteLine("All archive dedup regression tests passed.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(work, true);
        }
    }
}
