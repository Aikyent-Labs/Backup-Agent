using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Backup.Agent.Commands;

namespace CloudOrc.Backup.Agent.Tests.Commands;

/// <summary>localcopy.execute parameter checks ("Download to my computer").</summary>
public sealed class LocalCopyExecuteHandlerTests
{
    private static string LocalFolder => OperatingSystem.IsWindows() ? @"D:\CloudOrc Backups\Server 1" : "/home/user/CloudOrc Backups/Server 1";

    private static LocalCopyParameters Valid(Func<LocalCopyParameters, LocalCopyParameters>? change = null)
    {
        var p = new LocalCopyParameters
        {
            RunId = "8b1f0c2e-1d2a-4c1e-9a77-1f2e3d4c5b6a",
            CopyId = "copy-1",
            RepositoryId = "repo-1",
            Engine = BackupEngineNames.Kopia,
            TargetFolder = LocalFolder,
            Items = [new LocalCopyItem { RecoveryPointId = "rp-1", EngineSnapshotId = "abc123", SourceRoot = @"D:\2031003506\SAYJAAN-3506\CloudDrive", Name = "CloudDrive" }]
        };
        return change is null ? p : change(p);
    }

    [Fact]
    public void A_complete_request_is_accepted() => Assert.Null(LocalCopyExecuteHandler.Validate(Valid()));

    [Fact]
    public void The_server_path_may_be_a_Windows_path_on_any_computer()
    {
        // The source is the SERVER's folder; this computer (Linux/macOS too) never opens it.
        Assert.Null(LocalCopyExecuteHandler.Validate(Valid(p => new LocalCopyParameters
        {
            RunId = p.RunId, CopyId = p.CopyId, RepositoryId = p.RepositoryId, Engine = p.Engine, TargetFolder = p.TargetFolder,
            Items = [new LocalCopyItem { RecoveryPointId = "rp-1", EngineSnapshotId = "abc123", SourceRoot = "/srv/data", Name = "data" }]
        })));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("relative/folder")]
    [InlineData("C:\\")]
    [InlineData("/")]
    [InlineData("\\\\server\\share\\x")]
    public void Bad_local_folders_are_refused(string? folder) =>
        Assert.NotNull(LocalCopyExecuteHandler.Validate(Copy(Valid(), targetFolder: folder)));

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("CON")]
    [InlineData("name.")]
    [InlineData("x:y")]
    public void Item_names_must_be_plain_folder_names(string name) =>
        Assert.False(LocalCopyExecuteHandler.IsSafeFolderName(name));

    [Fact]
    public void Duplicate_item_names_are_refused()
    {
        var item = new LocalCopyItem { RecoveryPointId = "rp-1", EngineSnapshotId = "abc123", SourceRoot = @"D:\A", Name = "Data" };
        var twin = new LocalCopyItem { RecoveryPointId = "rp-2", EngineSnapshotId = "def456", SourceRoot = @"D:\B", Name = "data" };
        Assert.NotNull(LocalCopyExecuteHandler.Validate(Copy(Valid(), items: [item, twin])));
    }

    [Fact]
    public void Unsafe_selection_is_refused()
    {
        var item = new LocalCopyItem { RecoveryPointId = "rp-1", EngineSnapshotId = "abc123", SourceRoot = @"D:\A", Name = "A", Selection = ["..\\..\\Windows"] };
        Assert.NotNull(LocalCopyExecuteHandler.Validate(Copy(Valid(), items: [item])));
    }

    [Theory]
    [InlineData("weekly", 7)]
    [InlineData("dated", 0)]
    [InlineData("dated", 61)]
    public void Mode_and_keep_count_are_checked(string mode, int keep) =>
        Assert.NotNull(LocalCopyExecuteHandler.Validate(Copy(Valid(), mode: mode, keep: keep)));

    [Fact]
    public void Only_kopia_is_supported() =>
        Assert.NotNull(LocalCopyExecuteHandler.Validate(Copy(Valid(), engine: BackupEngineNames.Restic)));

    [Fact]
    public void A_tiny_speed_limit_is_refused() =>
        Assert.NotNull(LocalCopyExecuteHandler.Validate(Copy(Valid(), speed: 1000)));

    [Fact]
    public void The_command_is_allow_listed() => Assert.True(BackupCommandTypes.IsTyped(BackupCommandTypes.LocalCopyExecute));

    private static LocalCopyParameters Copy(LocalCopyParameters p, string? targetFolder = "\u0001", IReadOnlyList<LocalCopyItem>? items = null, string? mode = null, int? keep = null,
        string? engine = null, long? speed = null) => new()
    {
        RunId = p.RunId,
        CopyId = p.CopyId,
        RepositoryId = p.RepositoryId,
        Engine = engine ?? p.Engine,
        TargetFolder = targetFolder == "\u0001" ? p.TargetFolder : targetFolder,
        Items = items ?? p.Items,
        Mode = mode ?? p.Mode,
        KeepCount = keep ?? p.KeepCount,
        MaxDownloadBytesPerSecond = speed ?? p.MaxDownloadBytesPerSecond
    };
}
