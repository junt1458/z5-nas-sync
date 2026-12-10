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
    private Dictionary<long, List<string>>? archiveBySize;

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
                CREATE TABLE IF NOT EXISTS source_cache (
                    destination TEXT NOT NULL, card TEXT NOT NULL, source_path TEXT NOT NULL,
                    size INTEGER NOT NULL, modified INTEGER NOT NULL, sha256 TEXT NOT NULL,
                    PRIMARY KEY(destination, card, source_path, size, modified)
                );
                CREATE TABLE IF NOT EXISTS camera_seen (
                    destination TEXT NOT NULL, sha256 TEXT NOT NULL,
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

    // Index existing NAS files once per archive instance, including files moved or imported
    // outside this application's SQLite history. Hash only candidates of identical length.
    private void IndexArchive(CancellationToken token)
    {
        var index = new Dictionary<long, List<string>>();
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                token.ThrowIfCancellationRequested();
                if (string.Equals(child, staging, StringComparison.OrdinalIgnoreCase) ||
                    (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                directories.Push(child);
            }
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                token.ThrowIfCancellationRequested();
                if (!IsMedia(path)) continue;
                var info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (!index.TryGetValue(info.Length, out var paths))
                    index[info.Length] = paths = new List<string>();
                paths.Add(path);
            }
        }
        archiveBySize = index;
    }

    private string? FindExisting(long size, string hash, string source, string extension, CancellationToken token)
    {
        var relative = Lookup(hash);
        if (relative != null)
        {
            var path = Path.Combine(root, relative);
            if (Matches(path, size, hash)) return path;
        }

        if (archiveBySize == null) IndexArchive(token);
        if (!archiveBySize!.TryGetValue(size, out var candidates)) return null;
        string? normalized = null;
        bool triedNormalization = false;
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (Matches(candidate, size, hash)) return candidate;
            if (!File.Exists(candidate) || new FileInfo(candidate).Length != size) continue;
            string candidateExtension = Path.GetExtension(candidate);
            if (!string.Equals(extension, candidateExtension, StringComparison.OrdinalIgnoreCase) &&
                !(IsJpeg(extension) && IsJpeg(candidateExtension))) continue;
            if (!triedNormalization)
            {
                normalized = NikonBackupHash.Compute(source, extension);
                triedNormalization = true;
            }
            if (normalized != null && NikonBackupHash.Compute(candidate, candidateExtension) == normalized)
                return candidate;
        }
        return null;
    }

    private static bool IsJpeg(string extension) => extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

    private void IndexNew(string path, long size)
    {
        if (archiveBySize == null) return;
        if (!archiveBySize.TryGetValue(size, out var candidates))
            archiveBySize[size] = candidates = new List<string>();
        candidates.Add(path);
    }

    internal bool WasSeenOnCamera(string path)
    {
        string hash = Hash(path);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM camera_seen WHERE destination=$root AND sha256=$hash";
        cmd.Parameters.AddWithValue("$root", root);
        cmd.Parameters.AddWithValue("$hash", hash);
        return cmd.ExecuteScalar() != null;
    }

    private void RecordSource(string? card, string sourcePath, long size, DateTime modified, string hash, bool camera, string? originalHash = null)
    {
        using var cmd = db.CreateCommand();
        if (camera)
        {
            cmd.CommandText = "INSERT OR IGNORE INTO camera_seen VALUES ($root,$hash)";
            cmd.Parameters.AddWithValue("$root", root);
            cmd.Parameters.AddWithValue("$hash", hash);
            cmd.ExecuteNonQuery();
            if (originalHash != null && originalHash != hash)
            {
                cmd.Parameters["$hash"].Value = originalHash;
                cmd.ExecuteNonQuery();
            }
            cmd.Parameters.Clear();
        }
        if (card == null || modified.Year < 1980) return;
        cmd.CommandText = """
            INSERT INTO source_cache VALUES ($root,$card,$path,$size,$modified,$hash)
            ON CONFLICT(destination,card,source_path,size,modified) DO UPDATE SET sha256=excluded.sha256
            """;
        cmd.Parameters.AddWithValue("$root", root);
        cmd.Parameters.AddWithValue("$card", card);
        cmd.Parameters.AddWithValue("$path", sourcePath);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.Parameters.AddWithValue("$modified", modified.Ticks);
        cmd.Parameters.AddWithValue("$hash", hash);
        cmd.ExecuteNonQuery();
    }

    private bool Cached(string? card, string sourcePath, long size, DateTime modified)
    {
        if (card == null || modified.Year < 1980) return false;
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT sha256 FROM source_cache
            WHERE destination=$root AND card=$card AND source_path=$path AND size=$size AND modified=$modified
            """;
        cmd.Parameters.AddWithValue("$root", root);
        cmd.Parameters.AddWithValue("$card", card);
        cmd.Parameters.AddWithValue("$path", sourcePath);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.Parameters.AddWithValue("$modified", modified.Ticks);
        if (cmd.ExecuteScalar() is not string hash) return false;
        string? relative = Lookup(hash);
        // Validate the destination content, not merely the local history.
        return relative != null && Matches(Path.Combine(root, relative), size, hash);
    }

    public bool Import(string name, long expectedSize, DateTime modified, Action<Stream> download, CancellationToken token, string? card = null, string sourcePath = "", bool camera = false, bool forceVerify = false)
    {
        name = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(name) || !IsMedia(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
            throw new IOException("Invalid camera filename.");
        if (expectedSize <= 0) throw new IOException("Camera returned an invalid file size.");

        if (!forceVerify && Cached(card, sourcePath, expectedSize, modified))
        {
            SyncWorker.Log($"SKIP cache: {sourcePath} | {expectedSize} bytes | card={card}");
            return false;
        }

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
            string? existing = FindExisting(size, hash, local, Path.GetExtension(name), token);
            if (existing != null)
            {
                string archivedHash = Hash(existing);
                // Cache the actual bytes retained on NAS; the camera history also records the incoming raw hash.
                Remember(archivedHash, existing, size);
                RecordSource(card, sourcePath, size, modified, archivedHash, camera, hash);
                string reason = archivedHash == hash ? "SHA256" : "NIKON BACKUP";
                SyncWorker.Log($"SKIP {reason}: {sourcePath} | {size} bytes | SHA256={hash} | archived={archivedHash} | card={card ?? "unregistered"} -> {existing}");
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
            {
                SyncWorker.Log($"NAME COLLISION (different SHA256): {sourcePath} | incoming={hash} | existing={Hash(target)}");
                target = Path.Combine(directory, Path.GetFileNameWithoutExtension(name) + "_" + hash + Path.GetExtension(name));
            }
            if (File.Exists(target))
            {
                if (!Matches(target, size, hash)) throw new IOException($"Conflicting archive file: {target}");
                Remember(hash, target, size);
                RecordSource(card, sourcePath, size, modified, hash, camera);
                SyncWorker.Log($"SKIP existing target: {sourcePath} | SHA256={hash} -> {target}");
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
            IndexNew(target, size);
            Remember(hash, target, size);
            RecordSource(card, sourcePath, size, modified, hash, camera);
            SyncWorker.Log($"NEW: {sourcePath} | {size} bytes | SHA256={hash} | card={card ?? "unregistered"} -> {target}");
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
