using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Backup.Agent.Quarantine;

namespace CloudOrc.Backup.Agent.Tests.Backup;

public sealed class QuarantineFoldersTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
    private readonly string _base = Path.Combine(Path.GetTempPath(), "co-quarantine-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly QuarantineFolders _folders;

    public QuarantineFoldersTests()
    {
        _root = Path.Combine(_base, "Quarantine");
        Directory.CreateDirectory(_root);
        _folders = new QuarantineFolders(_root);
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_base, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }

            Directory.Delete(_base, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string MakeFolder(string name, params string[] files)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        foreach (var f in files)
        {
            var path = Path.Combine(dir, f);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "infected test content");
        }

        return dir;
    }

    private string Item() => Guid.NewGuid().ToString();

    [Fact]
    public void Cleanup_deletes_only_marked_folders_whose_date_has_passed()
    {
        var expired = MakeFolder("2026-11-01-aaaaaaaa", "Docs/eicar.docm");
        var later = MakeFolder("2026-12-10-bbbbbbbb", "x.pdf");
        var kept = MakeFolder("2026-10-01-cccccccc", "y.xlsm");
        var unmarked = MakeFolder("2026-09-01-dddddddd", "z.zip");
        var otherName = MakeFolder("Customer data", "keep.txt");
        var expiredId = Item();
        Assert.True(_folders.WriteMarker(expired, expiredId, Now.AddDays(-1), false, Now).Ok);
        Assert.True(_folders.WriteMarker(later, Item(), Now.AddDays(5), false, Now).Ok);
        Assert.True(_folders.WriteMarker(kept, Item(), null, true, Now).Ok);
        File.WriteAllText(Path.Combine(otherName, QuarantineFolders.MarkerFileName),
            $$"""{"kind":"cloudorc-quarantine","itemId":"{{Item()}}","expiresAt":"2020-01-01T00:00:00Z","keepForever":false}""");

        var results = _folders.CleanupExpired(Now);

        var only = Assert.Single(results);
        Assert.True(only.Deleted);
        Assert.Equal(expiredId, only.ItemId);
        Assert.False(Directory.Exists(expired));
        Assert.True(Directory.Exists(later));
        Assert.True(Directory.Exists(kept));
        Assert.True(Directory.Exists(unmarked));
        Assert.True(Directory.Exists(otherName));
    }

    [Fact]
    public void Cleanup_deletes_read_only_files_too()
    {
        var dir = MakeFolder("2026-11-01-abcdef12", "a/b/locked.docm");
        File.SetAttributes(Path.Combine(dir, "a", "b", "locked.docm"), FileAttributes.ReadOnly);
        Assert.True(_folders.WriteMarker(dir, Item(), Now.AddHours(-1), false, Now).Ok);

        Assert.True(Assert.Single(_folders.CleanupExpired(Now)).Deleted);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void Marker_is_refused_outside_the_quarantine_folder_or_for_other_names()
    {
        var outside = Path.Combine(_base, "2026-11-01-aaaaaaaa");
        Directory.CreateDirectory(outside);
        var nested = MakeFolder(Path.Combine("2026-11-01-aaaaaaaa", "2026-11-02-bbbbbbbb"));

        Assert.Equal(BackupReasonCodes.QuarantineFolderInvalid, _folders.WriteMarker(outside, Item(), Now, false, Now).ReasonCode);
        Assert.Equal(BackupReasonCodes.QuarantineFolderInvalid, _folders.WriteMarker(nested, Item(), Now, false, Now).ReasonCode);
        Assert.Equal(BackupReasonCodes.QuarantineFolderInvalid, _folders.WriteMarker(Path.Combine(_root, "Documents"), Item(), Now, false, Now).ReasonCode);
        Assert.Equal(BackupReasonCodes.QuarantineFolderInvalid, _folders.WriteMarker(Path.Combine(_root, "..", "2026-11-01-aaaaaaaa"), Item(), Now, false, Now).ReasonCode);
        Assert.Equal(BackupReasonCodes.QuarantineFolderInvalid, _folders.WriteMarker(MakeFolder("2026-11-01-cccccccc"), "../x", Now, false, Now).ReasonCode);
        Assert.Equal(BackupReasonCodes.QuarantineFolderInvalid, _folders.WriteMarker(MakeFolder("2026-11-01-dddddddd"), Item(), null, false, Now).ReasonCode);
    }

    [Fact]
    public void Missing_folder_is_reported_as_missing()
    {
        var gone = Path.Combine(_root, "2026-11-01-eeeeeeee");

        Assert.Equal(BackupReasonCodes.QuarantineFolderMissing, _folders.WriteMarker(gone, Item(), Now, false, Now).ReasonCode);
        Assert.Equal(BackupReasonCodes.QuarantineFolderMissing, _folders.Delete(gone, Item()).ReasonCode);
    }

    [Fact]
    public void Marker_can_be_changed_but_not_taken_over_by_another_entry()
    {
        var dir = MakeFolder("2026-11-01-12345678", "f.docm");
        var id = Item();
        Assert.True(_folders.WriteMarker(dir, id, Now.AddDays(30), false, Now).Ok);
        Assert.True(_folders.WriteMarker(dir, id, Now.AddDays(60), false, Now).Ok);

        var marker = _folders.ReadMarker(dir);
        Assert.NotNull(marker);
        Assert.Equal(Now.AddDays(60), marker!.ExpiresAt);

        Assert.Equal(BackupReasonCodes.QuarantineFolderInvalid, _folders.WriteMarker(dir, Item(), Now, false, Now).ReasonCode);
        Assert.Equal(BackupReasonCodes.QuarantineFolderInvalid, _folders.Delete(dir, Item()).ReasonCode);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void Keep_forever_is_never_deleted_by_the_cleanup_but_delete_now_works()
    {
        var dir = MakeFolder("2026-01-01-0badf00d", "evidence.docm");
        var id = Item();
        Assert.True(_folders.WriteMarker(dir, id, null, true, Now).Ok);

        Assert.Empty(_folders.CleanupExpired(Now.AddYears(5)));
        Assert.True(Directory.Exists(dir));

        Assert.True(_folders.Delete(dir, id).Ok);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void Delete_now_works_for_an_older_folder_without_a_marker()
    {
        var dir = MakeFolder("2026-11-01-deadbeef", "f.pdf");

        Assert.True(_folders.Delete(dir, Item()).Ok);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void A_link_inside_a_quarantine_folder_is_removed_but_its_target_is_never_touched()
    {
        var outside = Path.Combine(_base, "customer-data");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "important.xlsx"), "customer data");
        var dir = MakeFolder("2026-11-01-feedface", "f.docm");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(dir, "link"), outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // no right to create links on this machine
        }

        Assert.True(_folders.WriteMarker(dir, Item(), Now.AddDays(-1), false, Now).Ok);
        Assert.True(Assert.Single(_folders.CleanupExpired(Now)).Deleted);

        Assert.False(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(outside, "important.xlsx")));
    }

    [Fact]
    public void A_quarantine_folder_that_is_itself_a_link_is_never_used()
    {
        var outside = Path.Combine(_base, "elsewhere");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "data.txt"), "x");
        var link = Path.Combine(_root, "2026-11-01-0000aaaa");
        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        Assert.Equal(BackupReasonCodes.QuarantineFolderInvalid, _folders.Delete(link, Item()).ReasonCode);
        Assert.Empty(_folders.CleanupExpired(Now.AddYears(1)));
        Assert.True(File.Exists(Path.Combine(outside, "data.txt")));
    }

    [Fact]
    public void The_new_commands_are_allow_listed()
    {
        Assert.True(BackupCommandTypes.IsTyped(BackupCommandTypes.QuarantineUpdate));
        Assert.True(BackupCommandTypes.IsTyped(BackupCommandTypes.QuarantineDelete));
        Assert.Equal("backup.quarantine.v1", AgentCapabilities.BackupQuarantineV1);
    }
}
