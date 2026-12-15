using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Protocol;
using CloudOrc.Backup.Worker.Scanning;
using CloudOrc.Backup.Worker.Security;

namespace CloudOrc.Backup.Worker.Tests;

/// <summary>Backup security phase 2: file fingerprints, in-place encryption signs, restore guards.</summary>
public sealed class SecurityInspectorTests : IDisposable
{
    // Not EICAR: the machine's own antivirus would block reading it. Any content works for the hash.
    private const string Sample = "CloudOrc backup security test file";
    private static readonly string SampleSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(Sample)));

    private readonly string _root = Directory.CreateTempSubdirectory("cloudorc-sec-").FullName;
    private readonly string _cache = Directory.CreateTempSubdirectory("cloudorc-sec-cache-").FullName;

    public void Dispose()
    {
        Directory.Delete(_root, true);
        Directory.Delete(_cache, true);
    }

    private static BackupSecurityPolicy Policy(params string[] ext) => new() { HashExtensions = ext, CheckEncryption = true };

    private static byte[] FakeDocx(int size)
    {
        // "PK" header + text-like (low entropy) body, like a real Office file's first bytes
        var body = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("[Content_Types].xml word/document.xml ", size / 38 + 1)));
        var data = new byte[size];
        body.AsSpan(0, size).CopyTo(data);
        data[0] = (byte)'P';
        data[1] = (byte)'K';
        return data;
    }

    private string Put(string relative, byte[] data)
    {
        var full = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
        return full;
    }

    [Fact]
    public void Risky_file_gets_its_sha256()
    {
        var full = Put("Docs/eicar.com", Encoding.ASCII.GetBytes(Sample));
        var inspector = new FileSecurityInspector(Policy("com", "docm"), _cache);
        var info = new FileInfo(full);
        var verdict = inspector.Inspect(full, _root, "Docs/eicar.com", info.Length, info.LastWriteTimeUtc);
        Assert.Equal(SampleSha, verdict.Sha256);
        Assert.Null(verdict.Encrypted);
    }

    [Fact]
    public void Encrypted_docx_is_flagged_but_real_docx_and_random_zip_are_not()
    {
        var good = Put("good.docx", FakeDocx(20_000));
        var random = RandomNumberGenerator.GetBytes(20_000);
        var locked = Put("report.docx", random);      // header gone + random = encrypted in place
        var zip = Put("archive.7z", [0x37, 0x7A, 0xBC, 0xAF, .. RandomNumberGenerator.GetBytes(20_000)]); // compressed, header intact
        var notes = Put("notes.txt", random);         // no fixed header for .txt: never judged

        Assert.False(FileSecurityInspector.LooksEncrypted(good, "docx"));
        Assert.True(FileSecurityInspector.LooksEncrypted(locked, "docx"));
        Assert.False(FileSecurityInspector.LooksEncrypted(zip, "7z"));
        var inspector = new FileSecurityInspector(Policy(), _cache);
        var n = new FileInfo(notes);
        Assert.Null(inspector.Inspect(notes, _root, "notes.txt", n.Length, n.LastWriteTimeUtc).Encrypted);
        Assert.True(FileSecurityInspector.Entropy(random) > 7.9);
        Assert.True(FileSecurityInspector.Entropy(FakeDocx(8192)) < 5);
    }

    [Fact]
    public void Unchanged_files_come_from_the_cache_and_changed_ones_are_read_again()
    {
        var full = Put("macro.docm", FakeDocx(5_000));
        var info = new FileInfo(full);
        var first = new FileSecurityInspector(Policy("docm"), _cache);
        var a = first.Inspect(full, _root, "macro.docm", info.Length, info.LastWriteTimeUtc);
        first.SaveCache();
        Assert.Equal(1, first.Hashed);

        var second = new FileSecurityInspector(Policy("docm"), _cache);
        var b = second.Inspect(full, _root, "macro.docm", info.Length, info.LastWriteTimeUtc);
        Assert.Equal(a.Sha256, b.Sha256);
        Assert.Equal(0, second.Hashed);
        Assert.Equal(1, second.FromCache);
        second.SaveCache();

        File.WriteAllBytes(full, FakeDocx(6_000));
        info = new FileInfo(full);
        var third = new FileSecurityInspector(Policy("docm"), _cache);
        var c = third.Inspect(full, _root, "macro.docm", info.Length, info.LastWriteTimeUtc);
        Assert.Equal(1, third.Hashed);
        Assert.NotEqual(a.Sha256, c.Sha256);
    }

    [Fact]
    public void Byte_budget_and_file_size_limit_are_respected()
    {
        var big = Put("big.pdf", new byte[3_000]);
        var small = Put("small.pdf", new byte[1_500]);
        var policy = new BackupSecurityPolicy { HashExtensions = ["pdf"], HashMaxFileBytes = 2_000, HashMaxBytesPerRun = 1_000, CheckEncryption = false };
        var inspector = new FileSecurityInspector(policy, _cache);
        Assert.Null(inspector.Inspect(big, _root, "big.pdf", 3_000, DateTime.UtcNow).Sha256);     // over the file limit
        Assert.Null(inspector.Inspect(small, _root, "small.pdf", 1_500, DateTime.UtcNow).Sha256); // over the run budget
        Assert.Null(FileSecurityInspector.Create(new BackupSecurityPolicy { CheckEncryption = false }, _cache));
    }

    [Fact]
    public void Scanner_writes_sha256_and_enc_into_the_manifest_only_where_found()
    {
        Put("Docs/eicar.docm", Encoding.ASCII.GetBytes(Sample + new string(' ', 1100)));
        Put("Docs/locked.xlsx", RandomNumberGenerator.GetBytes(4_096));
        Put("Docs/plain.txt", Encoding.ASCII.GetBytes("hello"));
        var manifest = Path.Combine(_cache, "m.ndjson.gz");
        var inspector = new FileSecurityInspector(Policy("docm"), _cache);
        SourceScanner.Scan([new BackupSource { Path = _root }], manifest, 1000, null, CancellationToken.None, null, inspector);

        using var gz = new GZipStream(File.OpenRead(manifest), CompressionMode.Decompress);
        using var reader = new StreamReader(gz);
        var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var entries = lines.Select(l => JsonSerializer.Deserialize<ManifestEntry>(l, ProtocolJson.Options)!).ToList();
        Assert.Matches("^[0-9a-f]{64}$", entries.Single(e => e.Path == "Docs/eicar.docm").Sha256!);
        Assert.True(entries.Single(e => e.Path == "Docs/locked.xlsx").Encrypted);
        var plain = lines.Single(l => l.Contains("plain.txt", StringComparison.Ordinal));
        Assert.DoesNotContain("sha256", plain, StringComparison.Ordinal); // nothing extra for ordinary files
        Assert.DoesNotContain("\"enc\"", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void Restore_guard_refuses_selections_that_bring_back_an_infected_file()
    {
        string[] skips = ["Docs/eicar.com"];
        Assert.Null(RestoreSecurity.FindBlocked(["Docs/a.docx", "Photos"], skips));
        Assert.Equal("Docs/eicar.com", RestoreSecurity.FindBlocked(["Docs"], skips));
        Assert.Equal("Docs/eicar.com", RestoreSecurity.FindBlocked(["docs\\EICAR.com"], skips));
        Assert.Equal("Docs/eicar.com", RestoreSecurity.FindBlocked([null], skips)); // whole snapshot
        Assert.Null(RestoreSecurity.FindBlocked([null], []));
        Assert.Null(RestoreSecurity.FindBlocked(["Docs2"], skips)); // prefix of a name is not a parent folder
    }

    [Fact]
    public void Quarantine_marks_restored_files_unsafe()
    {
        var file = Put("q/evil.docm", FakeDocx(2_000));
        Assert.Equal(1, RestoreSecurity.MarkUnsafe(Path.Combine(_root, "q")));
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("ZoneId=3", File.ReadAllText(file + ":Zone.Identifier"), StringComparison.Ordinal);
        }
        else
        {
            Assert.False(File.GetUnixFileMode(file).HasFlag(UnixFileMode.UserExecute));
        }
    }
}
