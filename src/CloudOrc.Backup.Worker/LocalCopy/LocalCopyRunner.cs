using System.Diagnostics;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Backup.Worker.Engines;
using CloudOrc.Backup.Worker.Restore;

namespace CloudOrc.Backup.Worker.LocalCopy;

/// <summary>Item folder names (same rule as the agent's command check).</summary>
internal static class LocalCopyExecuteNames
{
    public static bool IsSafe(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 100 && name is not ("." or "..") && !name.Any(char.IsControl)
        && name.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']) < 0;
}

/// <summary>Where a local copy reads from: one CloudOrc server backup, read-only.</summary>
public interface ILocalCopySource
{
    /// <summary>Writes one folder of a snapshot into <paramref name="destination"/>; identical files are skipped.</summary>
    Task<RestoreOutcome> DownloadAsync(string snapshotId, string? relativePath, string destination, Action<JobProgress>? onProgress, CancellationToken ct);

    /// <summary>Relative entries ('/' separated, folders end with '/') below one folder of a snapshot; null = listing failed.</summary>
    Task<IReadOnlyList<string>?> ListAsync(string snapshotId, string? relativePath, CancellationToken ct);
}

/// <summary>Progress hooks of a local copy (the worker forwards them to Agent Core).</summary>
public sealed class LocalCopyCallbacks
{
    public Action<string> Stage { get; init; } = _ => { };
    public Action<JobProgress> Progress { get; init; } = _ => { };
    public Action<string, string> Log { get; init; } = (_, _) => { };
}

/// <summary>
/// "Download to my computer": copies a CloudOrc server's backup into a folder on this computer.
/// <list type="bullet">
/// <item>latest - one copy in "Latest", brought up to date: only new/changed files are downloaded, and files
/// deleted on the server are removed (unless most files vanished at once - then they are kept, see
/// <see cref="BackupReasonCodes.LocalMirrorGuard"/>).</item>
/// <item>dated - a new folder per download. It starts as a local copy of the newest earlier download, so only the
/// changes come over the internet; the oldest copies beyond keepCount are deleted.</item>
/// </list>
/// An interrupted download is resumed (identical files are skipped). The agent never deletes a folder that does
/// not carry this copy's marker, never writes into a system folder or a drive root and never follows a link.
/// </summary>
public static class LocalCopyRunner
{
    /// <summary>Free space kept on top of the estimate: 5 % + 64 MB.</summary>
    internal static long SafetyMargin(long estimate) => (estimate / 20) + (64L * 1024 * 1024);

    /// <summary>The mirror keeps files when more than this share of the local files would be deleted ...</summary>
    internal const double MirrorGuardShare = 0.5;

    /// <summary>... and at least this many files would go.</summary>
    internal const int MirrorGuardMinFiles = 20;

    public static async Task<WorkerResult> RunAsync(LocalCopyParameters p, ILocalCopySource source, LocalCopyCallbacks callbacks, Func<string, long?> freeBytes, DateTimeOffset now, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return await RunCoreAsync(p, source, callbacks, freeBytes, now, stopwatch, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new WorkerResult { State = BackupJobStates.Cancelled, ReasonCode = BackupReasonCodes.Cancelled, Message = "Cancelled. The next download continues where this one stopped." };
        }
        catch (RestoreRejectedException ex)
        {
            return Failed(BackupReasonCodes.LocalTargetInvalid, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failed(BackupReasonCodes.LocalDiskError, $"Could not write to the download folder: {ex.Message}");
        }
    }

    private static async Task<WorkerResult> RunCoreAsync(LocalCopyParameters p, ILocalCopySource source, LocalCopyCallbacks callbacks, Func<string, long?> freeBytes, DateTimeOffset now,
        Stopwatch stopwatch, CancellationToken ct)
    {
        // ---- the target folder: absolute, below a drive root, not a system folder, no link anywhere on the path.
        if (string.IsNullOrWhiteSpace(p.TargetFolder) || !Path.IsPathFullyQualified(p.TargetFolder) || string.IsNullOrWhiteSpace(p.CopyId) || p.Items.Count == 0)
        {
            return Failed(BackupReasonCodes.LocalTargetInvalid, "The download folder or the backup to download is missing.");
        }

        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.TargetFolder));
        var driveRoot = Path.GetPathRoot(target) ?? "";
        if (target.Length <= Path.TrimEndingDirectorySeparator(driveRoot).Length)
        {
            return Failed(BackupReasonCodes.LocalTargetInvalid, "Choose a folder, not a whole drive.");
        }

        if (PlatformPaths.ForbiddenRestoreRoots.Any(r => RestorePathGuard.IsInside(target, r)))
        {
            return Failed(BackupReasonCodes.LocalTargetInvalid, "The download folder cannot be inside a system folder (Windows, Program Files, ProgramData, /etc, /usr, /System ...).");
        }

        RestorePathGuard.EnsureNoReparsePointOnPath(target);
        Directory.CreateDirectory(target);

        var rootMarker = LocalCopyLayout.ReadRootMarker(target);
        if (rootMarker is not null && rootMarker.CopyId != p.CopyId)
        {
            return Failed(BackupReasonCodes.LocalTargetInvalid, "This folder already holds another CloudOrc download. Choose a different folder.");
        }

        LocalCopyLayout.EnsureIgnoreFile(target);
        if (rootMarker is null)
        {
            LocalCopyLayout.WriteRootMarker(target, new RootMarker { CopyId = p.CopyId, Label = p.Label, Mode = p.Mode });
        }

        // ---- where this download goes.
        var dated = p.Mode == LocalCopyModes.Dated;
        var pointTime = p.PointTime ?? now;
        string work, final;
        var seeded = false;
        if (dated)
        {
            var name = LocalCopyLayout.DatedFolderName(pointTime);
            final = Path.Combine(target, name);
            work = final + LocalCopyLayout.PartialSuffix;
            if (Directory.Exists(final) && LocalCopyLayout.ReadCopyMarker(final) is { State: LocalCopyLayout.StateComplete } done && done.CopyId == p.CopyId)
            {
                // The same server backup is already here (a repeated command): nothing to download.
                var deleted = ApplyRetention(target, p, final, callbacks);
                RecordRoot(target, p, pointTime, final);
                return Succeeded(p, final, 0, 0, 0, deleted, freeBytes(target), stopwatch, "This backup was already downloaded.");
            }
        }
        else
        {
            final = work = Path.Combine(target, LocalCopyLayout.LatestFolderName);
        }

        callbacks.Stage(BackupJobStates.Downloading);
        IReadOnlyList<string> earlierItems = LocalCopyLayout.ReadCopyMarker(work)?.Items ?? [];
        if (Directory.Exists(work))
        {
            if (RestorePathGuard.FindReparsePoint(work) is { } link)
            {
                return Failed(BackupReasonCodes.LocalTargetInvalid, $"The download folder contains a link or junction ({link}); remove it first.");
            }
        }
        else if (dated && LocalCopyLayout.CompleteDatedCopies(target, p.CopyId).LastOrDefault() is { } previous)
        {
            // Start from the newest earlier download: the internet then only carries what changed.
            callbacks.Log("info", $"Starting from the earlier download {Path.GetFileName(previous)}; only changes are downloaded.");
            CopyFolder(previous, work, ct);
            earlierItems = LocalCopyLayout.ReadCopyMarker(previous)?.Items ?? [];
            seeded = true;
        }

        // ---- free space: the backup minus what is already in the folder, plus a margin.
        Directory.CreateDirectory(work);
        var existing = FolderBytes(work);
        if (p.EstimatedBytes is > 0 && freeBytes(work) is { } free)
        {
            var needed = Math.Max(0, p.EstimatedBytes.Value - existing) + SafetyMargin(p.EstimatedBytes.Value);
            if (free < needed)
            {
                return Failed(BackupReasonCodes.LocalDiskFull,
                    $"Not enough free space for the download: {Gb(needed)} needed on {driveRoot}, only {Gb(free)} free. Free up space or choose another drive.");
            }
        }

        var started = now;
        LocalCopyLayout.WriteCopyMarker(work, Marker(p, LocalCopyLayout.StateInProgress, pointTime, started, null));
        // What is there before the download: afterwards, new or changed files are the ones really downloaded.
        var before = FileStamps(work, p);

        // ---- download every item (identical files are skipped, so this also resumes an interrupted run).
        var steps = p.Items.Sum(i => Math.Max(1, i.Selection.Count));
        var step = 0;
        foreach (var item in p.Items)
        {
            var itemFolder = Path.Combine(work, item.Name!);
            Directory.CreateDirectory(itemFolder);
            IReadOnlyList<string?> parts = item.Selection.Count == 0 ? [null] : item.Selection.Select(s => (string?)RestorePathGuard.NormalizeRelative(s)).ToList();
            foreach (var part in parts)
            {
                ct.ThrowIfCancellationRequested();
                var destination = part is null ? itemFolder : Path.Combine(itemFolder, part);
                if (!RestorePathGuard.IsInside(destination, itemFolder))
                {
                    return Failed(BackupReasonCodes.RestorePathUnsafe, "A selected path leaves the download folder.");
                }

                var index = step;
                var outcome = await source.DownloadAsync(item.EngineSnapshotId!, part, destination, progress =>
                {
                    var inner = progress.Percent ?? 0;
                    callbacks.Progress(new JobProgress
                    {
                        FilesDone = progress.FilesDone,
                        FilesTotal = progress.FilesTotal,
                        BytesRead = progress.BytesRead,
                        BytesTotal = progress.BytesTotal,
                        Percent = Math.Round(Math.Min(99, (index + (inner / 100.0)) * 100.0 / steps), 1)
                    });
                }, ct).ConfigureAwait(false);

                if (!outcome.Ok)
                {
                    return outcome.ReasonCode == BackupReasonCodes.Cancelled
                        ? new WorkerResult { State = BackupJobStates.Cancelled, ReasonCode = BackupReasonCodes.Cancelled, Message = "Cancelled. The next download continues where this one stopped." }
                        : Failed(outcome.ReasonCode ?? BackupReasonCodes.EngineFailed, outcome.Message ?? "The download failed. It continues where it stopped on the next try.");
                }

                step++;
                callbacks.Progress(new JobProgress { Percent = Math.Round(Math.Min(99, step * 100.0 / steps), 1) });
            }
        }

        // ---- remove what is no longer in the backup (latest with mirrorDeletes; always in a seeded dated copy).
        callbacks.Stage(BackupJobStates.Verifying);
        long removed = 0;
        string? guardMessage = null;
        if (!dated && p.MirrorDeletes || seeded)
        {
            var mirror = await MirrorAsync(p, work, source, callbacks, ct).ConfigureAwait(false);
            removed = mirror.Removed;
            guardMessage = mirror.GuardMessage;
            if (guardMessage is null)
            {
                // Folders of items an earlier download had but this one no longer has (the customer unticked them).
                foreach (var stale in earlierItems.Where(n => LocalCopyExecuteNames.IsSafe(n) && !p.Items.Any(i => PlatformPaths.Comparer.Equals(i.Name, n))))
                {
                    var folder = Path.Combine(work, stale);
                    if (Directory.Exists(folder) && TryDelete(folder, callbacks))
                    {
                        callbacks.Log("info", $"Removed {stale}: it is no longer part of this download.");
                    }
                }
            }
        }

        // ---- check what is on disk now: nothing may link outside the folder.
        var audit = AuditItems(work, p);
        if (audit.UnsafeLinks > 0)
        {
            return new WorkerResult
            {
                State = BackupJobStates.Partial,
                ReasonCode = BackupReasonCodes.RestorePathUnsafe,
                Message = $"Downloaded, but {audit.UnsafeLinks} link(s) point outside the download folder - check before use.",
                Summary = Summary(p, work, audit.Files, audit.Bytes, removed, 0, freeBytes(target), stopwatch, VerificationStates.VerificationFailed)
            };
        }

        if (!OperatingSystem.IsWindows())
        {
            MakeReadable(work);
        }

        // ---- finish: mark complete, move the dated folder into place, drop old copies.
        LocalCopyLayout.WriteCopyMarker(work, Marker(p, LocalCopyLayout.StateComplete, pointTime, started, DateTimeOffset.UtcNow));
        if (dated)
        {
            if (Directory.Exists(final))
            {
                Directory.Delete(final, recursive: true); // an incomplete leftover of the same copy (checked above it is not a complete one)
            }

            Directory.Move(work, final);
        }

        var copiesDeleted = dated ? ApplyRetention(target, p, final, callbacks) : 0;
        RecordRoot(target, p, pointTime, final);
        callbacks.Progress(new JobProgress { Percent = 100, FilesDone = audit.Files, FilesTotal = audit.Files, BytesRead = audit.Bytes, BytesTotal = audit.Bytes });

        var summary = Summary(p, final, audit.Files, audit.Bytes, removed, copiesDeleted, freeBytes(target), stopwatch, VerificationStates.Verified,
            downloaded: CountChanged(before, FileStamps(final, p)));
        return guardMessage is null
            ? new WorkerResult { State = BackupJobStates.Succeeded, Message = $"Downloaded to {final} ({audit.Files} files, {Gb(audit.Bytes)}).", Summary = summary }
            : new WorkerResult { State = BackupJobStates.Partial, ReasonCode = BackupReasonCodes.LocalMirrorGuard, Message = guardMessage, Summary = summary };
    }

    // ==================================================================== mirror

    internal sealed record MirrorResult(long Removed, string? GuardMessage);

    private static async Task<MirrorResult> MirrorAsync(LocalCopyParameters p, string work, ILocalCopySource source, LocalCopyCallbacks callbacks, CancellationToken ct)
    {
        var plans = new List<(string ItemFolder, HashSet<string> Expected)>();
        foreach (var item in p.Items)
        {
            var expected = new HashSet<string>(PlatformPaths.Comparer);
            IReadOnlyList<string?> parts = item.Selection.Count == 0 ? [null] : item.Selection.Select(s => (string?)RestorePathGuard.NormalizeRelative(s)).ToList();
            foreach (var part in parts)
            {
                ct.ThrowIfCancellationRequested();
                var listing = await source.ListAsync(item.EngineSnapshotId!, part, ct).ConfigureAwait(false);
                if (listing is null)
                {
                    callbacks.Log("warning", "Could not list the server backup; no local file was removed this time.");
                    return new MirrorResult(0, null);
                }

                if (part is not null)
                {
                    AddWithParents(expected, part);
                }

                foreach (var entry in listing)
                {
                    var relative = entry.TrimEnd('/').Replace('/', PlatformPaths.Separator);
                    if (relative.Length > 0)
                    {
                        AddWithParents(expected, part is null ? relative : Path.Combine(part, relative));
                    }
                }
            }

            plans.Add((Path.Combine(work, item.Name!), expected));
        }

        var plan = PlanRemovals(plans);
        if (plan.Files.Count == 0 && plan.Folders.Count == 0)
        {
            return new MirrorResult(0, null);
        }

        // Also protects against a listing we misread: everything just downloaded is in the backup, so normally
        // only a few stale files are left over.
        if (plan.Files.Count >= MirrorGuardMinFiles && plan.Files.Count > plan.LocalFiles * MirrorGuardShare)
        {
            var message = $"{plan.Files.Count} of {plan.LocalFiles} files are no longer in the server backup. They were KEPT in your download folder to be safe - check the server; they will be removed on the next download only if fewer go missing.";
            callbacks.Log("warning", message);
            return new MirrorResult(0, message);
        }

        long removed = 0;
        foreach (var file in plan.Files)
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                callbacks.Log("warning", $"Could not remove {file}: {ex.Message}");
            }
        }

        foreach (var folder in plan.Folders.OrderByDescending(f => f.Length))
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                callbacks.Log("warning", $"Could not remove folder {folder}: {ex.Message}");
            }
        }

        return new MirrorResult(removed, null);
    }

    internal sealed record RemovalPlan(IReadOnlyList<string> Files, IReadOnlyList<string> Folders, long LocalFiles);

    /// <summary>Local files/folders (below each item folder) that are not in the backup. Links are never followed.</summary>
    internal static RemovalPlan PlanRemovals(IEnumerable<(string ItemFolder, HashSet<string> Expected)> items)
    {
        var files = new List<string>();
        var folders = new List<string>();
        long localFiles = 0;
        foreach (var (itemFolder, expected) in items)
        {
            if (!Directory.Exists(itemFolder))
            {
                continue;
            }

            var pending = new Stack<string>();
            pending.Push(itemFolder);
            while (pending.Count > 0)
            {
                var dir = pending.Pop();
                IEnumerable<FileSystemInfo> entries;
                try
                {
                    entries = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var entry in entries)
                {
                    var relative = Path.GetRelativePath(itemFolder, entry.FullName);
                    var isLink = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
                    if (entry is DirectoryInfo && !isLink)
                    {
                        if (!expected.Contains(relative))
                        {
                            folders.Add(entry.FullName);
                        }

                        pending.Push(entry.FullName);
                        continue;
                    }

                    // Kopia's atomic-write temp files of an interrupted run are leftovers too.
                    localFiles++;
                    if (!expected.Contains(relative))
                    {
                        files.Add(entry.FullName);
                    }
                }
            }
        }

        return new RemovalPlan(files, folders, localFiles);
    }

    private static void AddWithParents(HashSet<string> set, string relative)
    {
        var current = relative;
        while (!string.IsNullOrEmpty(current) && set.Add(current))
        {
            current = Path.GetDirectoryName(current);
        }
    }

    // ==================================================================== retention + markers

    /// <summary>Keeps the newest keepCount complete dated copies of this copy and removes its stale partial folders.</summary>
    internal static long ApplyRetention(string target, LocalCopyParameters p, string current, LocalCopyCallbacks callbacks)
    {
        long deleted = 0;
        var complete = LocalCopyLayout.CompleteDatedCopies(target, p.CopyId!);
        var excess = complete.Count - Math.Max(1, p.KeepCount);
        foreach (var old in complete.Where(d => !PlatformPaths.Comparer.Equals(d, current)).Take(Math.Max(0, excess)))
        {
            if (TryDelete(old, callbacks))
            {
                deleted++;
            }
        }

        foreach (var partial in LocalCopyLayout.PartialCopies(target, p.CopyId!))
        {
            TryDelete(partial, callbacks);
        }

        return deleted;
    }

    private static bool TryDelete(string folder, LocalCopyCallbacks callbacks)
    {
        try
        {
            if (RestorePathGuard.FindReparsePoint(folder) is not null)
            {
                callbacks.Log("warning", $"Old download {Path.GetFileName(folder)} contains a link; left in place.");
                return false;
            }

            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            callbacks.Log("warning", $"Could not delete the old download {Path.GetFileName(folder)}: {ex.Message}");
            return false;
        }
    }

    private static void RecordRoot(string target, LocalCopyParameters p, DateTimeOffset pointTime, string folder) =>
        LocalCopyLayout.WriteRootMarker(target, new RootMarker
        {
            CopyId = p.CopyId!,
            Label = p.Label,
            Mode = p.Mode,
            LastRunId = p.RunId,
            LastPointTime = pointTime,
            LastCompletedAt = DateTimeOffset.UtcNow,
            LastFolder = Path.GetFileName(folder)
        });

    private static CopyMarker Marker(LocalCopyParameters p, string state, DateTimeOffset pointTime, DateTimeOffset started, DateTimeOffset? completed) => new()
    {
        CopyId = p.CopyId!,
        RunId = p.RunId,
        State = state,
        Label = p.Label,
        PointTime = pointTime,
        RecoveryPointIds = p.Items.Select(i => i.RecoveryPointId!).ToList(),
        Items = p.Items.Select(i => i.Name!).ToList(),
        StartedAt = started,
        CompletedAt = completed
    };

    // ==================================================================== helpers

    /// <summary>Copies a folder (no links followed), keeping file times so the next download can skip identical files.</summary>
    internal static void CopyFolder(string from, string to, CancellationToken ct)
    {
        Directory.CreateDirectory(to);
        foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }))
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.Name == LocalCopyLayout.CopyMarkerFileName)
            {
                continue;
            }

            var destination = Path.Combine(to, entry.Name);
            if (entry is DirectoryInfo dir)
            {
                CopyFolder(dir.FullName, destination, ct);
                Directory.SetLastWriteTimeUtc(destination, dir.LastWriteTimeUtc);
            }
            else if (entry is FileInfo file)
            {
                file.CopyTo(destination, overwrite: true);
                File.SetLastWriteTimeUtc(destination, file.LastWriteTimeUtc);
            }
        }
    }

    internal static long FolderBytes(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return 0;
        }

        long bytes = 0;
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
        {
            bytes += file.Length;
        }

        return bytes;
    }

    /// <summary>
    /// Linux/macOS: the agent runs as root, so make the copy readable for the computer's users (files 0644+,
    /// folders 0755+) and never writable by everyone, whatever modes the server's files had.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void MakeReadable(string folder)
    {
        const UnixFileMode groupOtherWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        const UnixFileMode fileRead = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        const UnixFileMode dirRead = fileRead | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        try
        {
            File.SetUnixFileMode(folder, (File.GetUnixFileMode(folder) | dirRead) & ~groupOtherWrite);
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                var wanted = entry is DirectoryInfo ? dirRead : fileRead;
                var mode = (entry.UnixFileMode | wanted) & ~groupOtherWrite;
                if (mode != entry.UnixFileMode)
                {
                    File.SetUnixFileMode(entry.FullName, mode);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Readable by root in any case; a mode we cannot change is not a failed download.
        }
    }

    private static JobResultSummary Summary(LocalCopyParameters p, string folder, long files, long bytes, long removed, long copiesDeleted, long? free, Stopwatch stopwatch, string verification, long? downloaded = null) => new()
    {
        LocalFilesDownloaded = downloaded,
        Engine = BackupEngineNames.Kopia,
        EngineSnapshots = p.Items.Select(i => new SnapshotRef { SourcePath = i.SourceRoot!, SnapshotId = i.EngineSnapshotId! }).ToList(),
        VerificationState = verification,
        RestoredFiles = files,
        RestoredBytes = bytes,
        RestoreTarget = folder,
        LocalFilesRemoved = removed,
        LocalCopiesDeleted = copiesDeleted,
        LocalFreeBytes = free,
        DurationMs = stopwatch.ElapsedMilliseconds
    };

    /// <summary>Files, bytes and outside-pointing links of the downloaded item folders (marker files not counted).</summary>
    /// <summary>Size + last write time of every file in the item folders, keyed by path relative to <paramref name="folder"/>.</summary>
    internal static Dictionary<string, (long Size, DateTime WriteUtc)> FileStamps(string folder, LocalCopyParameters p)
    {
        var map = new Dictionary<string, (long, DateTime)>(PlatformPaths.Comparer);
        foreach (var item in p.Items)
        {
            var root = Path.Combine(folder, item.Name!);
            if (!Directory.Exists(root))
            {
                continue;
            }

            try
            {
                foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }))
                {
                    map[Path.GetRelativePath(folder, file.FullName)] = (file.Length, file.LastWriteTimeUtc);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // counting only: a folder we cannot read is simply not counted
            }
        }

        return map;
    }

    /// <summary>Files that are new or differ (size or time) after the download.</summary>
    internal static long CountChanged(IReadOnlyDictionary<string, (long Size, DateTime WriteUtc)> before, IReadOnlyDictionary<string, (long Size, DateTime WriteUtc)> after) =>
        after.LongCount(kv => !before.TryGetValue(kv.Key, out var old) || old != kv.Value);

    private static (long Files, long Bytes, int UnsafeLinks) AuditItems(string folder, LocalCopyParameters p)
    {
        long files = 0, bytes = 0;
        var unsafeLinks = 0;
        foreach (var item in p.Items)
        {
            var a = RestorePathGuard.Audit(Path.Combine(folder, item.Name!));
            files += a.Files;
            bytes += a.Bytes;
            unsafeLinks += a.UnsafeLinks;
        }

        return (files, bytes, unsafeLinks);
    }

    private static WorkerResult Succeeded(LocalCopyParameters p, string folder, long files, long bytes, long removed, long copiesDeleted, long? free, Stopwatch stopwatch, string message)
    {
        var audit = AuditItems(folder, p);
        return new WorkerResult
        {
            State = BackupJobStates.Succeeded,
            Message = message,
            Summary = Summary(p, folder, files == 0 ? audit.Files : files, bytes == 0 ? audit.Bytes : bytes, removed, copiesDeleted, free, stopwatch, VerificationStates.Verified, downloaded: 0)
        };
    }

    internal static string Gb(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.0} GB"
        : $"{Math.Max(1, bytes / (1L << 20))} MB";

    private static WorkerResult Failed(string reasonCode, string message) =>
        new() { State = BackupJobStates.Failed, ReasonCode = reasonCode, Message = message };
}
