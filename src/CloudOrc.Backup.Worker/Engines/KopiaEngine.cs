using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudOrc.Agent.Contracts.Backup;

namespace CloudOrc.Backup.Worker.Engines;

/// <summary>
/// Kopia adapter (ADR-01 preferred prototype). Flags follow the Kopia command-line reference
/// (snapshot create / restore / verify, repository create|connect rclone|s3, policy set,
/// maintenance run). Design points:
/// - per-job config file in the job work dir + --no-persist-credentials: the password is never
///   written anywhere; it is supplied only via KOPIA_PASSWORD.
/// - stable --override-hostname/--override-username from the grant so snapshot history survives
///   reinstalls and machine renames.
/// - retention + VSS + ignore rules are Kopia policy on the source, applied at snapshot time.
/// - file/dir read errors are recorded (not fatal) and surface as PARTIAL.
/// PoC items (CO-DEV-BKP-001 M0): confirm the rclone child inherits Kopia's environment, and the
/// progress line format parsed by <see cref="ParseProgress"/>, against the pinned Kopia version.
/// </summary>
public sealed partial class KopiaEngine : IBackupEngine
{
    public string Name => BackupEngineNames.Kopia;

    private string? _connectedGrantId;

    /// <summary>
    /// Kopia saves the storage credentials it connected with in its (per-job, ACL-protected) config
    /// file and reuses them for every later command. When Core has renewed the grant since, connect
    /// again so the next command runs with the fresh, short-lived credentials (§10).
    /// </summary>
    private async Task<EngineOutcome> EnsureCurrentGrantAsync(EngineContext ctx, CancellationToken ct) =>
        _connectedGrantId is not null && _connectedGrantId != ctx.CurrentGrantId()
            ? await ConnectAsync(ctx, ct).ConfigureAwait(false)
            : EngineOutcome.Success;

    public async Task<EngineOutcome> ConnectAsync(EngineContext ctx, CancellationToken ct)
    {
        var grantId = ctx.CurrentGrantId();
        Directory.CreateDirectory(ctx.CacheDirectory);
        var storage = ctx.Storage();
        var common = new List<string>(storage.KopiaStorageArgs)
        {
            $"--cache-directory={ctx.CacheDirectory}",
            $"--content-cache-size-limit-mb={ctx.Budget.ContentCacheMb}",
            $"--metadata-cache-size-limit-mb={ctx.Budget.MetadataCacheMb}",
            $"--override-hostname={ctx.SnapshotHost}",
            $"--override-username={ctx.SnapshotUser}",
            "--no-check-for-updates"
        };

        var connect = await RunAsync(ctx, ["repository", "connect", .. common], ct).ConfigureAwait(false);
        if (connect.ExitCode != 0)
        {
            var reason = EngineErrorClassifier.Classify(connect.StderrTail);
            if (reason != BackupReasonCodes.RepositoryNotInitialized || !ctx.CreateIfMissing)
            {
                return EngineErrorClassifier.FromRun("kopia", "connect", connect);
            }

            ctx.Log("info", "Repository not initialized yet - creating it (first backup for this repository).");
            var create = await RunAsync(ctx, ["repository", "create", .. common], ct).ConfigureAwait(false);
            if (create.ExitCode != 0)
            {
                return EngineErrorClassifier.FromRun("kopia", "create", create);
            }
        }

        _connectedGrantId = grantId;
        if (ctx.Budget.MaxUploadBytesPerSecond is > 0)
        {
            var throttle = await RunAsync(ctx,
                ["repository", "throttle", "set", $"--upload-bytes-per-second={ctx.Budget.MaxUploadBytesPerSecond.Value.ToString(CultureInfo.InvariantCulture)}"], ct).ConfigureAwait(false);
            if (throttle.ExitCode != 0)
            {
                ctx.Log("warning", "Could not set the Kopia upload throttle; CPU and disk caps still apply.");
            }
        }

        return EngineOutcome.Success;
    }

    public async Task<EngineOutcome> PrepareSourceAsync(EngineContext ctx, BackupSource source, BackupRetention retention, BackupRunOptions options, CancellationToken ct)
    {
        if (await EnsureCurrentGrantAsync(ctx, ct).ConfigureAwait(false) is { Ok: false } reconnect)
        {
            return reconnect;
        }

        var args = new List<string> { "policy", "set", source.Path };
        void Keep(string flag, int? value)
        {
            if (value is not null)
            {
                args.Add($"--{flag}={value.Value.ToString(CultureInfo.InvariantCulture)}");
            }
        }

        Keep("keep-latest", retention.KeepLatest);
        Keep("keep-hourly", retention.KeepHourly);
        Keep("keep-daily", retention.KeepDaily);
        Keep("keep-weekly", retention.KeepWeekly);
        Keep("keep-monthly", retention.KeepMonthly);
        Keep("keep-annual", retention.KeepAnnual);
        if (OperatingSystem.IsWindows())
        {
            // Volume Shadow Copy is a Windows feature; Linux/macOS read files live (crash-consistent).
            args.Add($"--enable-volume-shadow-copy={(options.UseVss ? (options.VssMode == VssModes.Always ? "always" : "when-available") : "never")}");
        }

        args.AddRange(FolderCompressionArgs());
        args.Add($"--max-parallel-file-reads={Math.Max(1, ctx.Budget.Parallelism).ToString(CultureInfo.InvariantCulture)}");
        args.Add("--ignore-file-errors=true");
        args.Add("--ignore-dir-errors=true");
        args.Add("--one-file-system=true");
        args.Add("--clear-ignore");

        var set = await RunAsync(ctx, args, ct).ConfigureAwait(false);
        if (set.ExitCode != 0)
        {
            return EngineErrorClassifier.FromRun("kopia", "policy", set);
        }

        if (options.Excludes.Count > 0)
        {
            var ignore = new List<string> { "policy", "set", source.Path };
            ignore.AddRange(options.Excludes.Select(e => $"--add-ignore={e}"));
            var add = await RunAsync(ctx, ignore, ct).ConfigureAwait(false);
            if (add.ExitCode != 0)
            {
                return EngineErrorClassifier.FromRun("kopia", "policy", add);
            }
        }

        return EngineOutcome.Success;
    }

    /// <summary>
    /// Folder backups are compressed (zstd) BEFORE they are encrypted - Kopia compresses each chunk and then
    /// encrypts it (AES-256), so the storage only ever holds encrypted data. Text-like data (Tally, ledgers,
    /// CSV, logs, SQL) shrinks a lot; files that are already compressed are stored as they are (compressing
    /// them again only costs CPU). Kopia de-duplicates the "never compress" list, so setting it on every
    /// run is safe. Content already in the repository is reused as it is (it is never re-uploaded).
    /// </summary>
    internal const string FolderCompression = "zstd";

    internal static readonly string[] NeverCompressExtensions =
    [
        // images
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".heic", ".heif",
        // video / audio
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".m4v", ".mp3", ".m4a", ".aac", ".flac", ".ogg", ".opus",
        // archives and packages
        ".zip", ".rar", ".7z", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".lz4", ".cab", ".jar", ".apk",
        // documents that are ZIP files inside
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".epub",
        // already compressed
        ".pdf",
    ];

    internal static IEnumerable<string> FolderCompressionArgs()
    {
        yield return $"--compression={FolderCompression}";
        foreach (var ext in NeverCompressExtensions)
        {
            yield return $"--add-never-compress={ext}";
        }
    }

    /// <summary>
    /// Kopia writers for a backup: network-bound, so more than the CPU/disk parallelism (GOMAXPROCS and
    /// max-parallel-file-reads keep CPU and disk bounded). Older agents send no value: same as Parallelism.
    /// </summary>
    public static int UploadParallelism(WorkerBudget budget) =>
        Math.Clamp(Math.Max(budget.Parallelism, budget.UploadParallelism), 1, 32);

    public async Task<SnapshotOutcome> BackupAsync(EngineContext ctx, BackupSource source, BackupRunOptions options, Action<JobProgress, double?> onProgress, CancellationToken ct)
    {
        var lastBytes = 0L;
        var lastAt = DateTimeOffset.UtcNow;
        long? uploaded = null;
        ProgressCounts? counts = null;

        var run = await RunAsync(ctx,
            ["snapshot", "create", source.Path, "--json", $"--parallel={UploadParallelism(ctx.Budget).ToString(CultureInfo.InvariantCulture)}",
             $"--description=CloudOrc job {ctx.JobId}", $"--tags=cloudorc-job:{ctx.JobId}", "--progress", "--progress-update-interval=5s",
             .. (options.FullScan ? new[] { "--force-hash=100" } : [])],
            ct,
            onStderr: line =>
            {
                if (ParseProgress(line) is not { } p)
                {
                    return;
                }

                counts = ParseCounts(line) ?? counts;
                uploaded = p.BytesUploaded ?? uploaded;
                var now = DateTimeOffset.UtcNow;
                double? rate = null;
                if (p.BytesUploaded is { } up && now > lastAt)
                {
                    rate = Math.Max(0, (up - lastBytes) / (now - lastAt).TotalSeconds);
                    lastBytes = up;
                    lastAt = now;
                }

                onProgress(p, rate);
            },
            timeout: options.Timeout).ConfigureAwait(false);

        if (run.ExitCode != 0 || run.TimedOut || run.Cancelled)
        {
            var failed = EngineErrorClassifier.FromRun("kopia", "snapshot", run);
            return new SnapshotOutcome(false, failed.ReasonCode, failed.Message, TimedOut: run.TimedOut);
        }

        return ParseSnapshotManifest(run.StdoutText, uploaded, counts)
               ?? new SnapshotOutcome(false, BackupReasonCodes.EngineFailed, "kopia snapshot finished but its result could not be read.");
    }

    public Task<EngineOutcome> ApplyRetentionAsync(EngineContext ctx, BackupSource source, BackupRetention retention, CancellationToken ct) =>
        Task.FromResult(EngineOutcome.Success); // applied by Kopia itself from the source policy at snapshot time

    public async Task<EngineOutcome> VerifyAsync(EngineContext ctx, IReadOnlyList<string> snapshotIds, double verifyFilesPercent, CancellationToken ct)
    {
        if (await EnsureCurrentGrantAsync(ctx, ct).ConfigureAwait(false) is { Ok: false } reconnect)
        {
            return reconnect;
        }

        var args = new List<string> { "snapshot", "verify" };
        args.AddRange(snapshotIds);
        args.Add($"--verify-files-percent={verifyFilesPercent.ToString("0.###", CultureInfo.InvariantCulture)}");
        args.Add($"--file-parallelism={Math.Max(1, ctx.Budget.Parallelism).ToString(CultureInfo.InvariantCulture)}");
        var run = await RunAsync(ctx, args, ct).ConfigureAwait(false);
        return run.ExitCode == 0 ? EngineOutcome.Success : WithCode(EngineErrorClassifier.FromRun("kopia", "verify", run), BackupReasonCodes.VerificationFailed);
    }

    public async Task<RestoreOutcome> RestoreAsync(EngineContext ctx, string snapshotId, string sourceRoot, string? relativePath, string targetPath, string mode, CancellationToken ct)
    {
        if (await EnsureCurrentGrantAsync(ctx, ct).ConfigureAwait(false) is { Ok: false } reconnect)
        {
            return new RestoreOutcome(false, reconnect.ReasonCode, reconnect.Message);
        }

        var root = await ResolveRootObjectAsync(ctx, snapshotId, ct).ConfigureAwait(false);
        if (root is null)
        {
            return new RestoreOutcome(false, BackupReasonCodes.RestoreTargetInvalid, "The recovery point was not found in the repository.");
        }

        var source = string.IsNullOrEmpty(relativePath) ? root : $"{root}/{relativePath.Replace('\\', '/').TrimStart('/')}";
        var destination = string.IsNullOrEmpty(relativePath) ? targetPath : Path.Combine(targetPath, relativePath);

        if (mode == RestoreModes.SkipExisting)
        {
            // Kopia 0.23 has no "keep what exists" mode: --skip-existing still overwrites changed files
            // and --no-overwrite-files aborts on the first existing file (verified on Windows Server).
            // Restore into a fresh staging folder on the same volume, then move in only what is missing.
            var stagingDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination)) ?? targetPath, $".cloudorc-restore-{Guid.NewGuid():N}");
            var staged = Path.Combine(stagingDir, Path.GetFileName(Path.TrimEndingDirectorySeparator(destination)));
            try
            {
                var stage = await RunAsync(ctx,
                    ["snapshot", "restore", source, staged, $"--parallel={Math.Max(1, ctx.Budget.Parallelism).ToString(CultureInfo.InvariantCulture)}", "--skip-owners", "--no-overwrite-symlinks", "--no-overwrite-files"],
                    ct).ConfigureAwait(false);
                if (stage.ExitCode != 0)
                {
                    var stageFailed = EngineErrorClassifier.FromRun("kopia", "restore", stage);
                    return new RestoreOutcome(false, stageFailed.ReasonCode, stageFailed.Message);
                }

                MergeSkipExisting(staged, destination);
                return new RestoreOutcome(true, null, null);
            }
            finally
            {
                try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        var args = new List<string> { "snapshot", "restore", source, destination,$"--parallel={Math.Max(1, ctx.Budget.Parallelism).ToString(CultureInfo.InvariantCulture)}", "--skip-owners", "--no-overwrite-symlinks" };
        switch (mode)
        {
            case RestoreModes.Overwrite:
                args.AddRange(["--overwrite-files", "--overwrite-directories", "--write-files-atomically"]);
                break;
            default: // rename: target is a fresh directory, never existing data
                args.Add("--no-overwrite-files");
                break;
        }

        var run = await RunAsync(ctx, args, ct).ConfigureAwait(false);
        if (run.ExitCode == 0)
        {
            return new RestoreOutcome(true, null, null);
        }

        var failed = EngineErrorClassifier.FromRun("kopia", "restore", run);
        return new RestoreOutcome(false, failed.ReasonCode, failed.Message);
    }

    // ------------------------------------------------------------------ local copy ("Download to my computer")

    /// <summary>
    /// Brings <paramref name="destination"/> up to date with one folder of a snapshot: changed and new files
    /// are written (atomically), files that are already identical (same size and time) are skipped, so a
    /// repeated or interrupted download only fetches what is missing. Files that are no longer in the
    /// backup are NOT removed here - see <see cref="ListSnapshotEntriesAsync"/>.
    /// </summary>
    public async Task<RestoreOutcome> DownloadAsync(EngineContext ctx, string snapshotId, string? relativePath, string destination, Action<JobProgress>? onProgress, CancellationToken ct)
    {
        if (await EnsureCurrentGrantAsync(ctx, ct).ConfigureAwait(false) is { Ok: false } reconnect)
        {
            return new RestoreOutcome(false, reconnect.ReasonCode, reconnect.Message);
        }

        var root = await ResolveRootObjectAsync(ctx, snapshotId, ct).ConfigureAwait(false);
        if (root is null)
        {
            return new RestoreOutcome(false, BackupReasonCodes.RestoreTargetInvalid, "The server backup was not found in the repository.");
        }

        var source = string.IsNullOrEmpty(relativePath) ? root : $"{root}/{relativePath.Replace('\\', '/').Trim('/')}";
        var parallel = Math.Max(Math.Max(1, ctx.Budget.Parallelism), ctx.Budget.UploadParallelism);
        var run = await RunAsync(ctx,
            ["snapshot", "restore", source, destination, $"--parallel={parallel.ToString(CultureInfo.InvariantCulture)}", "--skip-owners",
                "--no-overwrite-symlinks", "--overwrite-files", "--overwrite-directories", "--skip-existing", "--write-files-atomically", "--ignore-permission-errors"],
            ct, onStderr: line =>
            {
                if (onProgress is not null && ParseRestoreProgress(line) is { } progress)
                {
                    onProgress(progress);
                }
            }).ConfigureAwait(false);
        if (run.ExitCode == 0)
        {
            return new RestoreOutcome(true, null, null);
        }

        if (run.Cancelled)
        {
            return new RestoreOutcome(false, BackupReasonCodes.Cancelled, "Cancelled.");
        }

        var failed = EngineErrorClassifier.FromRun("kopia", "restore", run);
        return new RestoreOutcome(false, failed.ReasonCode, failed.Message);
    }

    /// <summary>
    /// Every entry below one folder of a snapshot, as relative paths with '/' separators; folders end with '/'.
    /// Null when the listing failed (the caller then removes nothing).
    /// </summary>
    public async Task<IReadOnlyList<string>?> ListSnapshotEntriesAsync(EngineContext ctx, string snapshotId, string? relativePath, CancellationToken ct)
    {
        if (await EnsureCurrentGrantAsync(ctx, ct).ConfigureAwait(false) is { Ok: false })
        {
            return null;
        }

        var root = await ResolveRootObjectAsync(ctx, snapshotId, ct).ConfigureAwait(false);
        if (root is null)
        {
            return null;
        }

        var source = string.IsNullOrEmpty(relativePath) ? root : $"{root}/{relativePath.Replace('\\', '/').Trim('/')}";
        var entries = new List<string>();
        var unexpected = false;
        var run = await RunAsync(ctx, ["ls", "-r", source], ct, onStdout: line =>
        {
            var entry = ToRelativeListingEntry(source, line);
            if (entry is null)
            {
                unexpected |= line.Trim().Length > 0;
                return;
            }

            entries.Add(entry);
        }, captureStdout: false).ConfigureAwait(false);
        return run.ExitCode == 0 && !unexpected ? entries : null;
    }

    /// <summary>
    /// `kopia ls -r k123/sub` prints every entry with the listed object as prefix ("k123/sub/deep/c.txt",
    /// folders end with '/'; verified with Kopia 0.23.1). Returns the part below the prefix, or null for a line
    /// in any other shape - the caller then treats the whole listing as unusable and removes nothing.
    /// </summary>
    internal static string? ToRelativeListingEntry(string listedObject, string line)
    {
        var entry = line.TrimEnd('\r', '\n');
        var prefix = listedObject.TrimEnd('/') + "/";
        return entry.Length > prefix.Length && entry.StartsWith(prefix, StringComparison.Ordinal) ? entry[prefix.Length..] : null;
    }

    /// <summary>Limits download speed for this job's connection (Kopia repository throttle).</summary>
    public async Task<EngineOutcome> SetDownloadThrottleAsync(EngineContext ctx, long bytesPerSecond, CancellationToken ct)
    {
        var throttle = await RunAsync(ctx,
            ["repository", "throttle", "set", $"--download-bytes-per-second={bytesPerSecond.ToString(CultureInfo.InvariantCulture)}"], ct).ConfigureAwait(false);
        return throttle.ExitCode == 0 ? EngineOutcome.Success : EngineErrorClassifier.FromRun("kopia", "throttle", throttle);
    }

    /// <summary>
    /// Kopia restore progress, e.g. "Processed 120 (1.2 GB) of 480 (4.5 GB) 12.3 MB/s (26.7%) remaining 5m12s."
    /// (older builds print "Restored ..." instead of "Processed").
    /// </summary>
    internal static JobProgress? ParseRestoreProgress(string line)
    {
        var m = RestoreProgressPattern().Match(line);
        if (!m.Success)
        {
            return null;
        }

        static long? N(string v) => long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        var pct = RestorePercentPattern().Match(line);
        return new JobProgress
        {
            FilesDone = N(m.Groups[1].Value),
            BytesRead = EngineErrorClassifier.ParseSize(m.Groups[2].Value),
            FilesTotal = N(m.Groups[3].Value),
            BytesTotal = EngineErrorClassifier.ParseSize(m.Groups[4].Value),
            Percent = pct.Success && double.TryParse(pct.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? Math.Round(Math.Clamp(p, 0, 100), 1) : null
        };
    }

    [GeneratedRegex(@"(?:Processed|Restored)\s+(\d+)\s+\(([^)]+)\)\s+of\s+(\d+)\s+\(([^)]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex RestoreProgressPattern();

    [GeneratedRegex(@"\(([\d.]+)%\)", RegexOptions.CultureInvariant)]
    private static partial Regex RestorePercentPattern();

    /// <summary>
    /// "skip-existing" restore: moves every staged file whose target does not exist yet into place
    /// (creating folders as needed) and leaves every existing file untouched. Returns (moved, kept).
    /// </summary>
    internal static (int Moved, int Kept) MergeSkipExisting(string staged, string destination)
    {
        if (File.Exists(staged))
        {
            if (File.Exists(destination) || Directory.Exists(destination))
            {
                return (0, 1);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
            File.Move(staged, destination);
            return (1, 0);
        }

        if (!Directory.Exists(staged))
        {
            return (0, 0);
        }

        int moved = 0, kept = 0;
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.EnumerateDirectories(staged, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(staged, dir)));
        }

        foreach (var file in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(staged, file));
            if (File.Exists(target) || Directory.Exists(target))
            {
                kept++;
                continue;
            }

            File.Move(file, target);
            moved++;
        }

        return (moved, kept);
    }

    public async Task<EngineOutcome> MaintenanceAsync(EngineContext ctx, bool full, BackupRetention? retention, CancellationToken ct)
    {
        if (await EnsureCurrentGrantAsync(ctx, ct).ConfigureAwait(false) is { Ok: false } reconnect)
        {
            return reconnect;
        }

        // Maintenance must be owned by the identity running it; the job host/user is stable per repository.
        await RunAsync(ctx, ["maintenance", "set", "--owner=me"], ct).ConfigureAwait(false);
        var run = await RunAsync(ctx, ["maintenance", "run", full ? "--full" : "--no-full"], ct).ConfigureAwait(false);
        return run.ExitCode == 0 ? EngineOutcome.Success : EngineErrorClassifier.FromRun("kopia", "maintenance", run);
    }

    public async Task<EngineOutcome> PrepareStreamSourceAsync(EngineContext ctx, string virtualPath, BackupRetention retention, CancellationToken ct)
    {
        if (await EnsureCurrentGrantAsync(ctx, ct).ConfigureAwait(false) is { Ok: false } reconnect)
        {
            return reconnect;
        }

        var args = new List<string> { "policy", "set", virtualPath, "--compression=zstd-fastest" };
        void Keep(string flag, int? value)
        {
            if (value is not null)
            {
                args.Add($"--{flag}={value.Value.ToString(CultureInfo.InvariantCulture)}");
            }
        }

        Keep("keep-latest", retention.KeepLatest);
        Keep("keep-hourly", retention.KeepHourly);
        Keep("keep-daily", retention.KeepDaily);
        Keep("keep-weekly", retention.KeepWeekly);
        Keep("keep-monthly", retention.KeepMonthly);
        Keep("keep-annual", retention.KeepAnnual);
        var run = await RunAsync(ctx, args, ct).ConfigureAwait(false);
        return run.ExitCode == 0 ? EngineOutcome.Success : EngineErrorClassifier.FromRun("kopia", "policy", run);
    }

    public async Task<SnapshotOutcome> BackupStreamAsync(EngineContext ctx, string virtualPath, string fileName, Func<Stream, CancellationToken, Task> writeStream, CancellationToken ct)
    {
        if (await EnsureCurrentGrantAsync(ctx, ct).ConfigureAwait(false) is { Ok: false } reconnect)
        {
            return new SnapshotOutcome(false, reconnect.ReasonCode, reconnect.Message);
        }

        var run = await RunAsync(ctx,
            ["snapshot", "create", virtualPath, $"--stdin-file={fileName}", "--json",
             $"--description=CloudOrc job {ctx.JobId}", $"--tags=cloudorc-job:{ctx.JobId}"],
            ct, stdinSource: writeStream).ConfigureAwait(false);
        if (run.ExitCode != 0 || run.TimedOut || run.Cancelled)
        {
            var failed = EngineErrorClassifier.FromRun("kopia", "snapshot", run);
            return new SnapshotOutcome(false, failed.ReasonCode, failed.Message, TimedOut: run.TimedOut);
        }

        return ParseSnapshotManifest(run.StdoutText, null)
               ?? new SnapshotOutcome(false, BackupReasonCodes.EngineFailed, "kopia snapshot finished but its result could not be read.");
    }

    public async Task<EngineOutcome> DeleteSnapshotAsync(EngineContext ctx, string snapshotId, CancellationToken ct)
    {
        var run = await RunAsync(ctx, ["snapshot", "delete", snapshotId, "--delete"], ct).ConfigureAwait(false);
        return run.ExitCode == 0 ? EngineOutcome.Success : EngineErrorClassifier.FromRun("kopia", "delete", run);
    }

    public async Task<string?> FindSnapshotOfSameJobAsync(EngineContext ctx, string snapshotId, string sourcePath, CancellationToken ct)
    {
        var list = await RunAsync(ctx, ["snapshot", "list", "--json", "--all"], ct).ConfigureAwait(false);
        return list.ExitCode == 0 ? FindSnapshotOfSameJob(list.StdoutText, snapshotId, sourcePath) : null;
    }

    /// <summary>Pure part of <see cref="FindSnapshotOfSameJobAsync"/>: matches on the job description ("CloudOrc job &lt;id&gt;").</summary>
    internal static string? FindSnapshotOfSameJob(string listJson, string snapshotId, string sourcePath)
    {
        try
        {
            using var doc = JsonDocument.Parse(ExtractJson(listJson, '[', ']') ?? "[]");
            var manifests = doc.RootElement.EnumerateArray().Select(m => (
                Id: m.TryGetProperty("id", out var id) ? id.GetString() : null,
                Path: m.TryGetProperty("source", out var s) && s.TryGetProperty("path", out var p) ? p.GetString() : null,
                Description: m.TryGetProperty("description", out var d) ? d.GetString() : null)).ToList();
            var given = manifests.FirstOrDefault(m => m.Id == snapshotId);
            if (given.Id is null)
            {
                return null;
            }

            if (string.Equals(given.Path, sourcePath, StringComparison.OrdinalIgnoreCase))
            {
                return given.Id;
            }

            return string.IsNullOrEmpty(given.Description)
                ? null
                : manifests.LastOrDefault(m => m.Description == given.Description && string.Equals(m.Path, sourcePath, StringComparison.OrdinalIgnoreCase)).Id;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task DisconnectAsync(EngineContext ctx)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await RunAsync(ctx, ["repository", "disconnect"], cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    // ------------------------------------------------------------------ helpers

    private static Task<EngineRunResult> RunAsync(EngineContext ctx, IReadOnlyList<string> args, CancellationToken ct, Action<string>? onStderr = null, TimeSpan? timeout = null,
        Func<Stream, CancellationToken, Task>? stdinSource = null, Action<string>? onStdout = null, bool captureStdout = true)
    {
        var storage = ctx.Storage();
        var env = new Dictionary<string, string?>(storage.Environment, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in EngineErrorClassifier.GoRuntimeEnvironment(ctx.Budget))
        {
            env[k] = v;
        }

        env["KOPIA_PASSWORD"] = ctx.Password;
        env["KOPIA_CHECK_FOR_UPDATES"] = "false";
        env["KOPIA_LOG_DIR"] = Path.Combine(ctx.WorkDirectory, "logs");

        var full = new List<string>(args.Count + 3) { $"--config-file={Path.Combine(ctx.WorkDirectory, "kopia.repository.config")}", "--no-persist-credentials" };
        full.InsertRange(0, args);
        return EngineProcess.RunAsync(ctx.Engine.Path, full, env, ctx.WorkDirectory, onStdout, onStderr, timeout, ct, captureStdout, stdinSource);
    }

    private async Task<string?> ResolveRootObjectAsync(EngineContext ctx, string snapshotId, CancellationToken ct)
    {
        var list = await RunAsync(ctx, ["snapshot", "list", "--json", "--all"], ct).ConfigureAwait(false);
        if (list.ExitCode != 0)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(ExtractJson(list.StdoutText, '[', ']') ?? "[]");
            foreach (var manifest in doc.RootElement.EnumerateArray())
            {
                if (manifest.TryGetProperty("id", out var id) && id.GetString() == snapshotId
                    && manifest.TryGetProperty("rootEntry", out var rootEntry) && rootEntry.TryGetProperty("obj", out var obj))
                {
                    return obj.GetString();
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>Counters of the LAST Kopia progress line: hashed = new/changed files, cached = unchanged.</summary>
    internal sealed record ProgressCounts(long Hashed, long HashedBytes, long Cached, long Uploaded);

    internal static ProgressCounts? ParseCounts(string line)
    {
        var hashed = HashedPattern().Match(line);
        var cached = CachedPattern().Match(line);
        if (!hashed.Success && !cached.Success)
        {
            return null;
        }

        static long N(Match m) => m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var uploaded = UploadedPattern().Match(line);
        return new ProgressCounts(
            N(hashed),
            hashed.Success ? EngineErrorClassifier.ParseSize(hashed.Groups[2].Value) ?? 0 : 0,
            N(cached),
            uploaded.Success ? EngineErrorClassifier.ParseSize(uploaded.Groups[1].Value) ?? 0 : 0);
    }

    /// <summary>
    /// Kopia 0.23's `snapshot create --json` prints the snapshot manifest only (rootEntry.summ: size,
    /// files; no "stats" block), so new/changed vs unchanged come from the last progress line
    /// (hashed vs cached). Its "uploaded" counter is printed before the final pack flush, so the bytes
    /// of new data are reported as the larger of uploaded and hashed bytes (an upper bound after dedup).
    /// </summary>
    internal static SnapshotOutcome? ParseSnapshotManifest(string stdout, long? bytesUploaded, ProgressCounts? counts = null)
    {
        var json = ExtractJson(stdout, '{', '}');
        if (json is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var m = doc.RootElement;
            var id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrEmpty(id))
            {
                return null;
            }

            string? rootObj = null;
            long? files = null, bytes = null, errors = null;
            if (m.TryGetProperty("rootEntry", out var root))
            {
                rootObj = root.TryGetProperty("obj", out var o) ? o.GetString() : null;
                if (root.TryGetProperty("summ", out var summ))
                {
                    files = Long(summ, "files");
                    bytes = Long(summ, "size");
                    errors = Long(summ, "numFailed") ?? Long(summ, "errors");
                }
            }

            long? cached = null, nonCached = null, errorCount = null;
            if (m.TryGetProperty("stats", out var stats))
            {
                bytes ??= Long(stats, "totalSize");
                files ??= Long(stats, "fileCount");
                cached = Long(stats, "cachedFiles");
                nonCached = Long(stats, "nonCachedFiles");
                errorCount = Long(stats, "errorCount");
            }

            if (counts is not null)
            {
                nonCached ??= counts.Hashed;
                cached ??= counts.Cached;
                bytesUploaded = Math.Max(bytesUploaded ?? 0, Math.Max(counts.Uploaded, counts.HashedBytes));
            }

            return new SnapshotOutcome(true, null, null, id, rootObj, files, bytes, errors ?? errorCount ?? 0,
                FilesNew: null, FilesChanged: nonCached, FilesUnchanged: cached, BytesUploaded: bytesUploaded);
        }
        catch (JsonException)
        {
            return null;
        }

        static long? Long(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
    }

    private static string? ExtractJson(string text, char open, char close)
    {
        var start = text.IndexOf(open);
        var end = text.LastIndexOf(close);
        return start >= 0 && end > start ? text[start..(end + 1)] : null;
    }

    /// <summary>
    /// Lenient parse of Kopia's periodic progress line, e.g.
    /// " * 0 hashing, 1250 hashed (1.2 GB), 300 cached (5 GB), uploaded 400 MB, estimated 10 GB (50.0%) 2m left".
    /// Unrecognized lines return null (progress is best-effort; it never affects the job result).
    /// </summary>
    internal static JobProgress? ParseProgress(string line)
    {
        var hashed = HashedPattern().Match(line);
        var cached = CachedPattern().Match(line);
        var uploaded = UploadedPattern().Match(line);
        var estimated = EstimatedPattern().Match(line);
        if (!hashed.Success && !uploaded.Success && !estimated.Success)
        {
            return null;
        }

        long? Count(Match m) => m.Success && long.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

        var hashedBytes = hashed.Success ? EngineErrorClassifier.ParseSize(hashed.Groups[2].Value) : null;
        var cachedBytes = cached.Success ? EngineErrorClassifier.ParseSize(cached.Groups[2].Value) : null;
        double? percent = estimated.Success && double.TryParse(estimated.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) ? pct : null;

        return new JobProgress
        {
            FilesDone = (Count(hashed) ?? 0) + (Count(cached) ?? 0),
            BytesRead = (hashedBytes ?? 0) + (cachedBytes ?? 0),
            BytesUploaded = uploaded.Success ? EngineErrorClassifier.ParseSize(uploaded.Groups[1].Value) : null,
            BytesTotal = estimated.Success ? EngineErrorClassifier.ParseSize(estimated.Groups[1].Value) : null,
            Percent = percent
        };
    }

    private static EngineOutcome WithCode(EngineOutcome outcome, string code) =>
        outcome.ReasonCode is BackupReasonCodes.Cancelled or BackupReasonCodes.StorageUnavailable or BackupReasonCodes.StorageThrottled or BackupReasonCodes.StorageCredentialExpired
            ? outcome
            : outcome with { ReasonCode = code };

    [GeneratedRegex(@"(\d+) hashed \(([\d.,]+ ?[KMGTP]?i?B)\)", RegexOptions.IgnoreCase)]
    private static partial Regex HashedPattern();

    [GeneratedRegex(@"(\d+) cached \(([\d.,]+ ?[KMGTP]?i?B)\)", RegexOptions.IgnoreCase)]
    private static partial Regex CachedPattern();

    [GeneratedRegex(@"uploaded ([\d.,]+ ?[KMGTP]?i?B)", RegexOptions.IgnoreCase)]
    private static partial Regex UploadedPattern();

    [GeneratedRegex(@"estimated ([\d.,]+ ?[KMGTP]?i?B) \(([\d.]+)%\)", RegexOptions.IgnoreCase)]
    private static partial Regex EstimatedPattern();
}
