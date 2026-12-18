using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Backup.Worker.Engines;
using CloudOrc.Backup.Worker.LocalCopy;

namespace CloudOrc.Backup.Worker.Tests;

/// <summary>"Download to my computer": the local copy runner against an in-memory server backup.</summary>
public sealed class LocalCopyRunnerTests : IDisposable
{
    private readonly string _base = Directory.CreateTempSubdirectory("cloudorc-localcopy-").FullName;
    private readonly FakeSource _source = new();
    private readonly List<string> _logs = [];
    private static readonly DateTimeOffset Day1 = new(2026, 12, 18, 23, 0, 0, TimeSpan.Zero);

    public void Dispose() => Directory.Delete(_base, true);

    private string Target => Path.Combine(_base, "CloudOrc Backups", "Server 1");

    private LocalCopyParameters Params(string mode = LocalCopyModes.Latest, string snapshot = "s1", DateTimeOffset? point = null, int keep = 7, string runId = "run1",
        IReadOnlyList<string>? selection = null, string copyId = "copy1", long? estimate = null, IReadOnlyList<LocalCopyItem>? items = null) => new()
    {
        RunId = runId,
        CopyId = copyId,
        RepositoryId = "repo",
        Engine = BackupEngineNames.Kopia,
        TargetFolder = Target,
        Mode = mode,
        KeepCount = keep,
        PointTime = point ?? Day1,
        EstimatedBytes = estimate,
        Items = items ?? [new LocalCopyItem { RecoveryPointId = "rp1", EngineSnapshotId = snapshot, SourceRoot = @"D:\2031003506\SAYJAAN-3506\CloudDrive", Name = "CloudDrive", Selection = selection ?? [] }]
    };

    private Task<WorkerResult> Run(LocalCopyParameters p, long? free = null, CancellationToken ct = default) =>
        LocalCopyRunner.RunAsync(p, _source, new LocalCopyCallbacks { Log = (_, m) => _logs.Add(m) }, _ => free, Day1, ct);

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(parts));

    [Fact]
    public async Task Latest_downloads_everything_into_Latest_and_writes_markers()
    {
        _source.Add("s1", ("Company/ledger.txt", "v1"), ("readme.txt", "hello"));

        var result = await Run(Params());

        Assert.Equal(BackupJobStates.Succeeded, result.State);
        Assert.Equal("v1", Read(Target, "Latest", "CloudDrive", "Company", "ledger.txt"));
        Assert.Equal("hello", Read(Target, "Latest", "CloudDrive", "readme.txt"));
        Assert.Equal(LocalCopyLayout.StateComplete, LocalCopyLayout.ReadCopyMarker(Path.Combine(Target, "Latest"))!.State);
        Assert.Equal("run1", LocalCopyLayout.ReadRootMarker(Target)!.LastRunId);
        Assert.Contains("*", File.ReadAllText(Path.Combine(Target, LocalCopyLayout.IgnoreFileName)));
        Assert.Equal(2, result.Summary!.RestoredFiles);
        Assert.Equal(2, result.Summary.LocalFilesDownloaded);
    }

    [Fact]
    public async Task Latest_second_run_only_writes_changes_and_removes_deleted_files()
    {
        _source.Add("s1", ("a.txt", "1"), ("b.txt", "2"), ("old/c.txt", "3"));
        await Run(Params());
        _source.Add("s2", ("a.txt", "1"), ("b.txt", "2-changed"));
        _source.Writes.Clear();

        var result = await Run(Params(snapshot: "s2", runId: "run2"));

        Assert.Equal(BackupJobStates.Succeeded, result.State);
        Assert.Equal(["b.txt"], _source.Writes);
        Assert.Equal("2-changed", Read(Target, "Latest", "CloudDrive", "b.txt"));
        Assert.False(File.Exists(Path.Combine(Target, "Latest", "CloudDrive", "old", "c.txt")));
        Assert.False(Directory.Exists(Path.Combine(Target, "Latest", "CloudDrive", "old")));
        Assert.Equal(1, result.Summary!.LocalFilesRemoved);
        Assert.Equal(1, result.Summary.LocalFilesDownloaded); // only the changed file, not the 2 unchanged ones
    }

    [Fact]
    public async Task Latest_keeps_files_when_most_of_the_backup_vanished()
    {
        var files = Enumerable.Range(0, 30).Select(i => ($"f{i}.txt", "x")).ToArray();
        _source.Add("s1", files);
        await Run(Params());
        _source.Add("s2", ("f0.txt", "x"));

        var result = await Run(Params(snapshot: "s2", runId: "run2"));

        Assert.Equal(BackupJobStates.Partial, result.State);
        Assert.Equal(BackupReasonCodes.LocalMirrorGuard, result.ReasonCode);
        Assert.Equal(30, Directory.GetFiles(Path.Combine(Target, "Latest", "CloudDrive")).Length);
    }

    [Fact]
    public async Task Listing_failure_removes_nothing()
    {
        _source.Add("s1", ("a.txt", "1"), ("b.txt", "2"));
        await Run(Params());
        _source.Add("s2", ("a.txt", "1"));
        _source.FailListing = true;

        var result = await Run(Params(snapshot: "s2", runId: "run2"));

        Assert.Equal(BackupJobStates.Succeeded, result.State);
        Assert.True(File.Exists(Path.Combine(Target, "Latest", "CloudDrive", "b.txt")));
    }

    [Fact]
    public async Task Interrupted_download_resumes_without_fetching_finished_files_again()
    {
        _source.Add("s1", ("a.txt", "1"), ("b.txt", "2"));
        _source.FailAfterWrites = 1;
        var first = await Run(Params());
        Assert.Equal(BackupJobStates.Failed, first.State);

        _source.FailAfterWrites = null;
        _source.Writes.Clear();
        var second = await Run(Params());

        Assert.Equal(BackupJobStates.Succeeded, second.State);
        Assert.Equal(["b.txt"], _source.Writes);
    }

    [Fact]
    public async Task Dated_creates_one_folder_per_download_and_keeps_the_newest()
    {
        _source.Add("s1", ("a.txt", "day1"));
        _source.Add("s2", ("a.txt", "day2"));
        _source.Add("s3", ("a.txt", "day3"), ("new.txt", "n"));

        await Run(Params(LocalCopyModes.Dated, "s1", Day1, keep: 2));
        await Run(Params(LocalCopyModes.Dated, "s2", Day1.AddDays(1), keep: 2, runId: "run2"));
        _source.Writes.Clear();
        var third = await Run(Params(LocalCopyModes.Dated, "s3", Day1.AddDays(2), keep: 2, runId: "run3"));

        Assert.Equal(BackupJobStates.Succeeded, third.State);
        var copies = LocalCopyLayout.CompleteDatedCopies(Target, "copy1").Select(Path.GetFileName).ToList();
        Assert.Equal([LocalCopyLayout.DatedFolderName(Day1.AddDays(1)), LocalCopyLayout.DatedFolderName(Day1.AddDays(2))], copies);
        Assert.Equal("day3", Read(Target, copies[1]!, "CloudDrive", "a.txt"));
        Assert.Equal("day2", Read(Target, copies[0]!, "CloudDrive", "a.txt"));
        // Seeded from the previous copy: only the changed and the new file came over the "internet".
        Assert.Equal(["a.txt", "new.txt"], _source.Writes.Order().ToList());
        Assert.Equal(1, third.Summary!.LocalCopiesDeleted);
    }

    [Fact]
    public async Task Dated_seeded_copy_drops_files_deleted_on_the_server()
    {
        _source.Add("s1", ("a.txt", "1"), ("gone.txt", "2"), ("c.txt", "3"));
        _source.Add("s2", ("a.txt", "1"), ("c.txt", "3"));
        await Run(Params(LocalCopyModes.Dated, "s1", Day1));

        await Run(Params(LocalCopyModes.Dated, "s2", Day1.AddDays(1), runId: "run2"));

        var second = Path.Combine(Target, LocalCopyLayout.DatedFolderName(Day1.AddDays(1)), "CloudDrive");
        Assert.False(File.Exists(Path.Combine(second, "gone.txt")));
        Assert.True(File.Exists(Path.Combine(Target, LocalCopyLayout.DatedFolderName(Day1), "CloudDrive", "gone.txt")));
    }

    [Fact]
    public async Task Dated_same_backup_again_downloads_nothing()
    {
        _source.Add("s1", ("a.txt", "1"));
        await Run(Params(LocalCopyModes.Dated, "s1", Day1));
        _source.Writes.Clear();

        var again = await Run(Params(LocalCopyModes.Dated, "s1", Day1, runId: "run2"));

        Assert.Equal(BackupJobStates.Succeeded, again.State);
        Assert.Empty(_source.Writes);
    }

    [Fact]
    public async Task Retention_never_touches_folders_without_this_copys_marker()
    {
        _source.Add("s1", ("a.txt", "1"));
        Directory.CreateDirectory(Path.Combine(Target, "2020-01-01_0000"));
        File.WriteAllText(Path.Combine(Target, "2020-01-01_0000", "mine.txt"), "customer file");

        await Run(Params(LocalCopyModes.Dated, "s1", Day1, keep: 1));
        await Run(Params(LocalCopyModes.Dated, "s1", Day1.AddDays(1), keep: 1, runId: "run2"));

        Assert.True(File.Exists(Path.Combine(Target, "2020-01-01_0000", "mine.txt")));
        Assert.Single(LocalCopyLayout.CompleteDatedCopies(Target, "copy1"));
    }

    [Fact]
    public async Task Not_enough_free_space_fails_before_downloading()
    {
        _source.Add("s1", ("a.txt", "1"));

        var result = await Run(Params(estimate: 10L << 30), free: 1L << 30);

        Assert.Equal(BackupJobStates.Failed, result.State);
        Assert.Equal(BackupReasonCodes.LocalDiskFull, result.ReasonCode);
        Assert.Empty(_source.Writes);
    }

    [Fact]
    public async Task A_folder_of_another_copy_is_refused()
    {
        _source.Add("s1", ("a.txt", "1"));
        await Run(Params(copyId: "copyA"));

        var result = await Run(Params(copyId: "copyB"));

        Assert.Equal(BackupJobStates.Failed, result.State);
        Assert.Equal(BackupReasonCodes.LocalTargetInvalid, result.ReasonCode);
    }

    [Fact]
    public async Task A_drive_root_or_system_folder_is_refused()
    {
        _source.Add("s1", ("a.txt", "1"));
        var root = Path.GetPathRoot(_base)!;
        var system = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "CloudOrcTest") : "/etc/cloudorc-test";

        var atRoot = await LocalCopyRunner.RunAsync(new LocalCopyParameters
        {
            RunId = "r", CopyId = "c", RepositoryId = "repo", Engine = BackupEngineNames.Kopia, TargetFolder = root, Items = Params().Items
        }, _source, new LocalCopyCallbacks(), _ => null, Day1, default);
        var inSystem = await LocalCopyRunner.RunAsync(new LocalCopyParameters
        {
            RunId = "r", CopyId = "c", RepositoryId = "repo", Engine = BackupEngineNames.Kopia, TargetFolder = system, Items = Params().Items
        }, _source, new LocalCopyCallbacks(), _ => null, Day1, default);

        Assert.Equal(BackupReasonCodes.LocalTargetInvalid, atRoot.ReasonCode);
        Assert.Equal(BackupReasonCodes.LocalTargetInvalid, inSystem.ReasonCode);
    }

    [Fact]
    public async Task Selection_downloads_only_the_chosen_folders_and_cleans_up_unselected_ones()
    {
        _source.Add("s1", ("Tally/Data/c.900", "t"), ("Excel/sheet.xlsx", "e"), ("other.txt", "o"));

        await Run(Params());
        Assert.True(File.Exists(Path.Combine(Target, "Latest", "CloudDrive", "Excel", "sheet.xlsx")));

        var result = await Run(Params(selection: ["Tally"], runId: "run2"));

        Assert.Equal(BackupJobStates.Succeeded, result.State);
        Assert.Equal("t", Read(Target, "Latest", "CloudDrive", "Tally", "Data", "c.900"));
        Assert.False(File.Exists(Path.Combine(Target, "Latest", "CloudDrive", "Excel", "sheet.xlsx")));
        Assert.False(File.Exists(Path.Combine(Target, "Latest", "CloudDrive", "other.txt")));
    }

    [Fact]
    public async Task Unticked_server_folder_is_removed_from_Latest()
    {
        _source.Add("s1", ("a.txt", "1"));
        _source.Add("s9", ("b.txt", "2"));
        var two = new List<LocalCopyItem>
        {
            new() { RecoveryPointId = "rp1", EngineSnapshotId = "s1", SourceRoot = @"D:\One", Name = "One" },
            new() { RecoveryPointId = "rp9", EngineSnapshotId = "s9", SourceRoot = @"D:\Two", Name = "Two" }
        };
        await Run(Params(items: two));
        Assert.True(Directory.Exists(Path.Combine(Target, "Latest", "Two")));

        await Run(Params(items: [two[0]], runId: "run2"));

        Assert.False(Directory.Exists(Path.Combine(Target, "Latest", "Two")));
        Assert.True(File.Exists(Path.Combine(Target, "Latest", "One", "a.txt")));
    }

    [Fact]
    public async Task Cancel_returns_cancelled_and_keeps_what_was_downloaded()
    {
        _source.Add("s1", ("a.txt", "1"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await Run(Params(), ct: cts.Token);

        Assert.Equal(BackupJobStates.Cancelled, result.State);
    }

    [Theory]
    [InlineData("k12/sub", "k12/sub/deep/c.txt", "deep/c.txt")]
    [InlineData("k12", "k12/empty/", "empty/")]
    [InlineData("k12", "other/x.txt", null)]
    [InlineData("k12", "k12/", null)]
    public void Kopia_listing_lines_are_made_relative(string listed, string line, string? expected) =>
        Assert.Equal(expected, KopiaEngine.ToRelativeListingEntry(listed, line));

    [Fact]
    public void Kopia_restore_progress_is_parsed()
    {
        var p = KopiaEngine.ParseRestoreProgress("Processed 120 (1.2 GB) of 480 (4.5 GB) 12.3 MB/s (26.7%) remaining 5m12s.");

        Assert.NotNull(p);
        Assert.Equal(120, p!.FilesDone);
        Assert.Equal(480, p.FilesTotal);
        Assert.Equal(26.7, p.Percent);
        Assert.Null(KopiaEngine.ParseRestoreProgress("Restoring to local filesystem (D:\\x) with parallelism=8..."));
    }

    /// <summary>
    /// Server backup in memory. Like Kopia --skip-existing, an existing file with the same size and time is
    /// skipped; every other file is (re)written and recorded in <see cref="Writes"/>.
    /// </summary>
    private sealed class FakeSource : ILocalCopySource
    {
        private static readonly DateTime FileTime = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        private readonly Dictionary<string, Dictionary<string, string>> _snapshots = [];

        public List<string> Writes { get; } = [];
        public bool FailListing { get; set; }
        public int? FailAfterWrites { get; set; }

        public void Add(string snapshot, params (string Path, string Content)[] files) =>
            _snapshots[snapshot] = files.ToDictionary(f => f.Path, f => f.Content);

        public Task<RestoreOutcome> DownloadAsync(string snapshotId, string? relativePath, string destination, Action<JobProgress>? onProgress, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var prefix = relativePath is null ? "" : relativePath.Replace('\\', '/').Trim('/') + "/";
            foreach (var (path, content) in _snapshots[snapshotId].Where(f => f.Key.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var file = Path.Combine(destination, path[prefix.Length..].Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(file) && new FileInfo(file).Length == content.Length && File.GetLastWriteTimeUtc(file) == FileTime && File.ReadAllText(file) == content)
                {
                    continue;
                }

                if (FailAfterWrites is { } limit && Writes.Count >= limit)
                {
                    return Task.FromResult(new RestoreOutcome(false, BackupReasonCodes.StorageUnavailable, "network dropped"));
                }

                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, content);
                File.SetLastWriteTimeUtc(file, FileTime);
                Writes.Add(path);
                onProgress?.Invoke(new JobProgress { FilesDone = Writes.Count, Percent = 50 });
            }

            return Task.FromResult(new RestoreOutcome(true, null, null));
        }

        public Task<IReadOnlyList<string>?> ListAsync(string snapshotId, string? relativePath, CancellationToken ct)
        {
            if (FailListing)
            {
                return Task.FromResult<IReadOnlyList<string>?>(null);
            }

            var prefix = relativePath is null ? "" : relativePath.Replace('\\', '/').Trim('/') + "/";
            var entries = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var path in _snapshots[snapshotId].Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var relative = path[prefix.Length..];
                entries.Add(relative);
                var parts = relative.Split('/');
                for (var i = 1; i < parts.Length; i++)
                {
                    entries.Add(string.Join('/', parts[..i]) + "/");
                }
            }

            return Task.FromResult<IReadOnlyList<string>?>(entries.ToList());
        }
    }
}
