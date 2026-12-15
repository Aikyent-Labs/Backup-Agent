using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;

namespace CloudOrc.Backup.Worker.Security;

/// <summary>What the inspector found for one file (both null = nothing to report).</summary>
public readonly record struct FileVerdict(string? Sha256, bool? Encrypted);

/// <summary>
/// Backup security checks done while the file list of a backup is written (security phase 2):
/// <list type="bullet">
/// <item>SHA-256 of risky file types (Office macro files, PDF, archives ...) so the server can match
/// them against its threat list - also years later, without reading the backup again;</item>
/// <item>"encrypted in place": a file whose type has a fixed header (docx = "PK", pdf = "%PDF", jpg ...)
/// that lost the header AND looks random is what ransomware leaves behind even when it keeps the
/// file name. The server counts these per backup.</item>
/// </list>
/// Only new or changed files are read: a small cache in the engine cache folder remembers the result
/// per (path, size, mtime). Per-file and per-run byte limits keep a backup from being held up.
/// Read errors (locked file, no access) are ignored - the file is simply not checked this time.
/// </summary>
public sealed class FileSecurityInspector
{
    public const string CacheFileName = "security-inspect-cache.json.gz";

    /// <summary>Bytes read for the header + randomness check.</summary>
    internal const int SampleBytes = 8 * 1024;

    /// <summary>Shannon entropy (bits per byte) above which a sample counts as random / encrypted.</summary>
    internal const double EncryptedEntropy = 7.5;

    private static readonly byte[] Zip = "PK"u8.ToArray();
    private static readonly byte[] Ole = [0xD0, 0xCF, 0x11, 0xE0];

    /// <summary>File types with a fixed header (magic bytes at offset 0).</summary>
    private static readonly Dictionary<string, byte[][]> Headers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["docx"] = [Zip], ["docm"] = [Zip], ["dotx"] = [Zip], ["dotm"] = [Zip],
        ["xlsx"] = [Zip], ["xlsm"] = [Zip], ["xltx"] = [Zip], ["xltm"] = [Zip], ["xlam"] = [Zip], ["xlsb"] = [Zip],
        ["pptx"] = [Zip], ["pptm"] = [Zip], ["ppsx"] = [Zip], ["potx"] = [Zip],
        ["odt"] = [Zip], ["ods"] = [Zip], ["odp"] = [Zip], ["zip"] = [Zip], ["jar"] = [Zip], ["epub"] = [Zip],
        ["doc"] = [Ole], ["xls"] = [Ole], ["ppt"] = [Ole], ["msg"] = [Ole], ["dot"] = [Ole], ["xlt"] = [Ole],
        ["jpg"] = [[0xFF, 0xD8, 0xFF]], ["jpeg"] = [[0xFF, 0xD8, 0xFF]],
        ["png"] = [[0x89, 0x50, 0x4E, 0x47]],
        ["gif"] = ["GIF8"u8.ToArray()],
        ["bmp"] = ["BM"u8.ToArray()],
        ["tif"] = [[0x49, 0x49, 0x2A, 0x00], [0x4D, 0x4D, 0x00, 0x2A]], ["tiff"] = [[0x49, 0x49, 0x2A, 0x00], [0x4D, 0x4D, 0x00, 0x2A]],
        ["rar"] = ["Rar!"u8.ToArray()],
        ["7z"] = [[0x37, 0x7A, 0xBC, 0xAF]],
        ["gz"] = [[0x1F, 0x8B]],
        ["sqlite"] = ["SQLite format 3"u8.ToArray()], ["db"] = ["SQLite format 3"u8.ToArray()],
        ["mp4"] = [], // ftyp at offset 4: handled below
        ["pdf"] = [], // "%PDF" may follow a few junk bytes: handled below
    };

    private readonly BackupSecurityPolicy _policy;
    private readonly HashSet<string> _hashExtensions;
    private readonly string? _cachePath;
    private readonly Dictionary<string, CacheItem> _previous;
    private readonly Dictionary<string, CacheItem> _seen = new(StringComparer.Ordinal);
    private long _hashBudget;
    private int _encryptionBudget;

    public FileSecurityInspector(BackupSecurityPolicy policy, string? cacheDirectory)
    {
        _policy = policy;
        _hashExtensions = new HashSet<string>(policy.HashExtensions.Select(e => e.Trim().TrimStart('.').ToLowerInvariant()).Where(e => e.Length > 0), StringComparer.OrdinalIgnoreCase);
        _cachePath = cacheDirectory is null ? null : Path.Combine(cacheDirectory, CacheFileName);
        _previous = LoadCache(_cachePath);
        _hashBudget = Math.Max(0, policy.HashMaxBytesPerRun);
        _encryptionBudget = Math.Max(0, policy.EncryptionCheckMaxFiles);
    }

    /// <summary>Files hashed / checked / found encrypted in this run (for the job log).</summary>
    public int Hashed { get; private set; }
    public int Checked { get; private set; }
    public int EncryptedFound { get; private set; }
    public int FromCache { get; private set; }

    public static FileSecurityInspector? Create(BackupSecurityPolicy? policy, string? cacheDirectory) =>
        policy is null || (policy.HashExtensions.Count == 0 && !policy.CheckEncryption) ? null : new FileSecurityInspector(policy, cacheDirectory);

    /// <summary>Checks one file of the backup (fullPath on disk; root + relative as in the manifest).</summary>
    public FileVerdict Inspect(string fullPath, string root, string relative, long size, DateTime mtimeUtc)
    {
        var ext = Path.GetExtension(relative).TrimStart('.').ToLowerInvariant();
        var wantsHash = _hashExtensions.Contains(ext) && size > 0 && size <= _policy.HashMaxFileBytes;
        var wantsCheck = _policy.CheckEncryption && Headers.ContainsKey(ext) && size >= 1024;
        if (!wantsHash && !wantsCheck)
        {
            return default;
        }

        var key = root + "\u0000" + relative;
        var stamp = $"{size}|{mtimeUtc.Ticks}";
        if (_previous.TryGetValue(key, out var cached) && cached.Stamp == stamp && (!wantsHash || cached.Sha256 is not null))
        {
            FromCache++;
            _seen[key] = cached;
            if (cached.Encrypted == true)
            {
                EncryptedFound++;
            }

            return new FileVerdict(wantsHash ? cached.Sha256 : null, cached.Encrypted == true ? true : null);
        }

        string? sha = null;
        bool? encrypted = null;
        var checkedNow = false;
        try
        {
            if (wantsCheck && _encryptionBudget > 0)
            {
                _encryptionBudget--;
                Checked++;
                checkedNow = true;
                if (LooksEncrypted(fullPath, ext))
                {
                    encrypted = true;
                    EncryptedFound++;
                }
            }

            if (wantsHash && _hashBudget >= size)
            {
                sha = Sha256Of(fullPath);
                _hashBudget -= size;
                Hashed++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return default; // locked / no access: try again next backup
        }

        // Only complete results are remembered (a file skipped for budget is checked next time).
        if ((!wantsHash || sha is not null) && (!wantsCheck || checkedNow))
        {
            _seen[key] = new CacheItem(stamp, sha, encrypted);
        }

        return new FileVerdict(sha, encrypted);
    }

    /// <summary>Writes the cache (only files seen in this run, so deleted files drop out).</summary>
    public void SaveCache()
    {
        if (_cachePath is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
            var tmp = _cachePath + ".tmp";
            using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var gz = new GZipStream(file, CompressionLevel.Fastest))
            {
                JsonSerializer.Serialize(gz, _seen);
            }

            File.Move(tmp, _cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a missing cache only means the next backup reads the files again
        }
    }

    private static Dictionary<string, CacheItem> LoadCache(string? path)
    {
        if (path is null || !File.Exists(path))
        {
            return new Dictionary<string, CacheItem>(StringComparer.Ordinal);
        }

        try
        {
            using var file = File.OpenRead(path);
            using var gz = new GZipStream(file, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<Dictionary<string, CacheItem>>(gz) is { } loaded
                ? new Dictionary<string, CacheItem>(loaded, StringComparer.Ordinal)
                : new Dictionary<string, CacheItem>(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new Dictionary<string, CacheItem>(StringComparer.Ordinal);
        }
    }

    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

    internal static string Sha256Of(string path)
    {
        using var stream = OpenShared(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>True when a typed file lost its header and its first bytes look random.</summary>
    internal static bool LooksEncrypted(string path, string ext)
    {
        var buffer = new byte[SampleBytes];
        int read;
        using (var stream = OpenShared(path))
        {
            read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        }

        var sample = buffer.AsSpan(0, read);
        return !HeaderMatches(sample, ext) && Entropy(sample) >= EncryptedEntropy;
    }

    internal static bool HeaderMatches(ReadOnlySpan<byte> sample, string ext)
    {
        if (ext == "pdf")
        {
            return sample[..Math.Min(sample.Length, 1024)].IndexOf("%PDF"u8) >= 0;
        }

        if (ext == "mp4")
        {
            return sample.Length >= 8 && sample.Slice(4, 4).SequenceEqual("ftyp"u8);
        }

        if (!Headers.TryGetValue(ext, out var heads) || heads.Length == 0)
        {
            return true;
        }

        foreach (var head in heads)
        {
            if (sample.StartsWith(head))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Shannon entropy in bits per byte (0 = all equal, 8 = perfectly random).</summary>
    internal static double Entropy(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            return 0;
        }

        Span<int> counts = stackalloc int[256];
        foreach (var b in data)
        {
            counts[b]++;
        }

        double entropy = 0;
        foreach (var c in counts)
        {
            if (c == 0)
            {
                continue;
            }

            var p = (double)c / data.Length;
            entropy -= p * Math.Log2(p);
        }

        return entropy;
    }

    internal sealed record CacheItem(string Stamp, string? Sha256, bool? Encrypted);
}

/// <summary>Restore-side protections for infected files (security phase 2).</summary>
public static class RestoreSecurity
{
    /// <summary>
    /// The selection may not bring back a file the server marked infected: an item that IS such a file
    /// or a folder that contains one (or the whole snapshot) is refused. Returns the first offending
    /// skip path, or null when the restore is clean.
    /// </summary>
    public static string? FindBlocked(IReadOnlyList<string?> items, IReadOnlyList<string> skipPaths)
    {
        if (skipPaths.Count == 0)
        {
            return null;
        }

        static string Norm(string p) => p.Replace('\\', '/').Trim('/');
        var skips = skipPaths.Select(Norm).Where(p => p.Length > 0).ToList();
        foreach (var item in items)
        {
            var it = item is null ? string.Empty : Norm(item);
            foreach (var skip in skips)
            {
                if (it.Length == 0 || string.Equals(skip, it, StringComparison.OrdinalIgnoreCase)
                    || skip.StartsWith(it + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return skip;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Quarantine restore: marks every restored file as unsafe. Windows: "Mark of the Web" (Zone 3 =
    /// Internet) so Office opens it in Protected View and SmartScreen warns before running it;
    /// Linux/macOS: execute permission removed. Returns the number of files marked.
    /// </summary>
    public static int MarkUnsafe(string target)
    {
        IEnumerable<string> files = File.Exists(target)
            ? [target]
            : Directory.Exists(target)
                ? Directory.EnumerateFiles(target, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                : [];
        var marked = 0;
        foreach (var file in files)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    File.WriteAllText(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII);
                }
                else
                {
                    var mode = File.GetUnixFileMode(file);
                    File.SetUnixFileMode(file, mode & ~(UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute));
                }

                marked++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // best effort: the file is still only inside the quarantine folder
            }
        }

        return marked;
    }
}
