using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;

namespace CameraSync;

internal sealed class Archive : IDisposable
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    { ".nef", ".jpg", ".jpeg", ".mov", ".mp4", ".tif", ".tiff" };
    private readonly string root;
    private readonly string staging;
    private readonly SqliteConnection db;

    public static bool IsMedia(string name) => Extensions.Contains(Path.GetExtension(name));

    public Archive(string destination)
    {
        if (!Path.IsPathFullyQualified(destination))
            throw new ArgumentException("NAS destination must be an absolute path.");
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (!Directory.Exists(root)) throw new IOException($"NAS destination is unavailable: {root}");
        staging = Path.Combine(root, ".camera-sync-staging");
        Directory.CreateDirectory(staging);
        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Settings.DataDirectory, "history.sqlite3")
        }.ToString());
        db.Open();
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS imports (
                    destination TEXT NOT NULL, sha256 TEXT NOT NULL,
                    relative_path TEXT NOT NULL, size INTEGER NOT NULL,
                    PRIMARY KEY(destination, sha256)
                );
                """;
            cmd.ExecuteNonQuery();
        }
        catch { db.Dispose(); throw; }
    }

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private string? Lookup(string hash)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT relative_path FROM imports WHERE destination=$root AND sha256=$hash";
        cmd.Parameters.AddWithValue("$root", root);
        cmd.Parameters.AddWithValue("$hash", hash);
        return cmd.ExecuteScalar() as string;
    }

    private void Remember(string hash, string path, long size)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            INSERT INTO imports(destination, sha256, relative_path, size)
            VALUES ($root,$hash,$path,$size)
            ON CONFLICT(destination,sha256) DO UPDATE SET relative_path=excluded.relative_path,size=excluded.size
            """;
        cmd.Parameters.AddWithValue("$root", root);
        cmd.Parameters.AddWithValue("$hash", hash);
        cmd.Parameters.AddWithValue("$path", Path.GetRelativePath(root, path));
        cmd.Parameters.AddWithValue("$size", size);
        cmd.ExecuteNonQuery();
    }

    private static bool Matches(string path, long size, string hash) =>
        File.Exists(path) && new FileInfo(path).Length == size && Hash(path) == hash;

    public bool Import(string name, long expectedSize, DateTime modified, Action<Stream> download, CancellationToken token)
    {
        name = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(name) || !IsMedia(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
            throw new IOException("Invalid camera filename.");
        if (expectedSize <= 0) throw new IOException("Camera returned an invalid file size.");

        string local = Path.Combine(Settings.DataDirectory, Guid.NewGuid().ToString("N") + ".partial");
        string partial = Path.Combine(staging, Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            using (var output = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                download(output);
            token.ThrowIfCancellationRequested();
            long size = new FileInfo(local).Length;
            if (size != expectedSize) throw new IOException($"Incomplete download: {size}/{expectedSize}");
            string hash = Hash(local);
            string? relative = Lookup(hash);
            if (relative != null && Matches(Path.Combine(root, relative), size, hash))
            {
                SyncWorker.Log($"Duplicate: {name} -> {relative}");
                return false;
            }

            // WPD modification timestamp, not EXIF capture time. Unknown timestamps go to undated.
            var folder = modified.Year >= 1980 && modified.Year <= DateTime.Now.Year + 1
                ? Path.Combine(modified.ToString("yyyy", CultureInfo.InvariantCulture),
                               modified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                : "undated";
            string directory = Path.Combine(root, folder);
            Directory.CreateDirectory(directory);
            string target = Path.Combine(directory, name);
            if (File.Exists(target) && !Matches(target, size, hash))
                target = Path.Combine(directory, Path.GetFileNameWithoutExtension(name) + "_" + hash + Path.GetExtension(name));
            if (File.Exists(target))
            {
                if (!Matches(target, size, hash)) throw new IOException($"Conflicting archive file: {target}");
                Remember(hash, target, size);
                return false;
            }

            using (var input = File.OpenRead(local))
            using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(true);
            }
            if (!Matches(partial, size, hash)) throw new IOException("NAS verification failed.");
            if (modified.Year >= 1980 && modified.Year <= DateTime.Now.Year + 1)
                File.SetLastWriteTime(partial, modified);
            token.ThrowIfCancellationRequested();
            File.Move(partial, target, overwrite: false);
            Remember(hash, target, size);
            SyncWorker.Log($"Imported: {target} ({size} bytes)");
            return true;
        }
        finally
        {
            try { File.Delete(local); } catch { }
            try { File.Delete(partial); } catch { }
        }
    }

    public void Dispose() => db.Dispose();
}
