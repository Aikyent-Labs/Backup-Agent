using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Backup.Agent.Platform;

namespace CloudOrc.Backup.Agent.Quarantine;

/// <summary>Written by the agent into every quarantine folder the server knows about (backup.quarantine.update).</summary>
public sealed class QuarantineMarker
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = QuarantineFolders.MarkerKind;
    [JsonPropertyName("itemId")] public required string ItemId { get; init; }
    [JsonPropertyName("expiresAt")] public DateTimeOffset? ExpiresAt { get; init; }
    [JsonPropertyName("keepForever")] public bool KeepForever { get; init; }
    [JsonPropertyName("updatedAt")] public DateTimeOffset UpdatedAt { get; init; }
}

public sealed record QuarantineResult(bool Ok, string? ReasonCode = null, string? Message = null)
{
    public static readonly QuarantineResult Success = new(true);
    public static QuarantineResult Fail(string reasonCode, string message) => new(false, reasonCode, message);
}

public sealed record QuarantineCleanupEntry(string ItemId, string Folder, bool Deleted, string? Error);

/// <summary>
/// The agent's quarantine folder (infected files an admin restored for investigation, one sub-folder per
/// restore: yyyy-MM-dd-&lt;8 hex&gt;). Deletes only:
///   - direct sub-folders of the quarantine folder with that name pattern,
///   - never through a link (junction / symlink) - links inside are removed, their targets never touched,
///   - on its own (cleanup) only folders that carry the marker file with a passed date and no "keep".
/// </summary>
public sealed partial class QuarantineFolders
{
    public const string MarkerFileName = ".cloudorc-quarantine.json";
    public const string MarkerKind = "cloudorc-quarantine";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public QuarantineFolders(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    /// <summary>Same place the server sends quarantine restores to (detections.service quarantineFolder).</summary>
    public static string DefaultRoot => OperatingSystem.IsWindows()
        ? Path.Combine(AgentPlatform.DefaultDataDirectory, "Quarantine")
        : Path.Combine(AgentPlatform.DefaultDataDirectory, "quarantine");

    public string Root { get; }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}-[0-9a-fA-F]{8}$")]
    private static partial Regex FolderNamePattern();

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,64}$")]
    private static partial Regex ItemIdPattern();

    public static bool IsSafeItemId(string? itemId) => itemId is not null && ItemIdPattern().IsMatch(itemId);

    /// <summary>A server-given folder is accepted only as a direct, correctly named child of <see cref="Root"/>.</summary>
    public bool TryResolve(string? folder, out string fullPath, out string? error)
    {
        fullPath = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(folder))
        {
            error = "The folder is missing.";
            return false;
        }

        string candidate;
        try
        {
            candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "The folder is not a valid path.";
            return false;
        }

        var parent = Path.GetDirectoryName(candidate);
        if (parent is null || !string.Equals(Path.TrimEndingDirectorySeparator(parent), Root, PathComparison))
        {
            error = "The folder is not inside the quarantine folder of this agent.";
            return false;
        }

        if (!FolderNamePattern().IsMatch(Path.GetFileName(candidate)))
        {
            error = "The folder is not a quarantine folder.";
            return false;
        }

        if (IsLink(Root))
        {
            error = "The quarantine folder is a link; nothing is changed.";
            return false;
        }

        fullPath = candidate;
        return true;
    }

    public QuarantineMarker? ReadMarker(string folder)
    {
        try
        {
            var file = Path.Combine(folder, MarkerFileName);
            if (!File.Exists(file) || IsLink(file))
            {
                return null;
            }

            var marker = JsonSerializer.Deserialize<QuarantineMarker>(File.ReadAllText(file), Json);
            return marker is not null && marker.Kind == MarkerKind && IsSafeItemId(marker.ItemId) ? marker : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>backup.quarantine.update: the delete date (or "keep") of one folder.</summary>
    public QuarantineResult WriteMarker(string? folder, string? itemId, DateTimeOffset? expiresAt, bool keepForever, DateTimeOffset now)
    {
        if (!IsSafeItemId(itemId))
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderInvalid, "itemId is missing or invalid.");
        }

        if (!keepForever && expiresAt is null)
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderInvalid, "expiresAt is required unless keepForever is set.");
        }

        if (!TryResolve(folder, out var full, out var error))
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderInvalid, error!);
        }

        if (!Directory.Exists(full))
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderMissing, "The quarantine folder is no longer on this computer.");
        }

        if (IsLink(full))
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderInvalid, "The quarantine folder is a link; nothing is changed.");
        }

        var existing = ReadMarker(full);
        if (existing is not null && !string.Equals(existing.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderInvalid, "The folder belongs to another quarantine entry.");
        }

        var marker = new QuarantineMarker { ItemId = itemId!, ExpiresAt = keepForever ? null : expiresAt, KeepForever = keepForever, UpdatedAt = now };
        var target = Path.Combine(full, MarkerFileName);
        var temp = target + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(marker, Json));
            File.Move(temp, target, overwrite: true);
            return QuarantineResult.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(temp);
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineDeleteFailed, $"The marker file could not be written: {ex.Message}");
        }
    }

    /// <summary>backup.quarantine.delete: removes one folder now (admin). A marker of another entry stops it.</summary>
    public QuarantineResult Delete(string? folder, string? itemId)
    {
        if (!IsSafeItemId(itemId))
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderInvalid, "itemId is missing or invalid.");
        }

        if (!TryResolve(folder, out var full, out var error))
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderInvalid, error!);
        }

        if (!Directory.Exists(full))
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderMissing, "The quarantine folder is no longer on this computer.");
        }

        if (IsLink(full))
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderInvalid, "The quarantine folder is a link; nothing is deleted.");
        }

        var marker = ReadMarker(full);
        if (marker is not null && !string.Equals(marker.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineFolderInvalid, "The folder belongs to another quarantine entry.");
        }

        try
        {
            DeleteTree(full);
            return QuarantineResult.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return QuarantineResult.Fail(BackupReasonCodes.QuarantineDeleteFailed, $"The folder could not be deleted: {ex.Message}");
        }
    }

    /// <summary>Deletes every marked folder whose date has passed. Folders without a marker are never touched.</summary>
    public IReadOnlyList<QuarantineCleanupEntry> CleanupExpired(DateTimeOffset now)
    {
        var results = new List<QuarantineCleanupEntry>();
        if (!Directory.Exists(Root) || IsLink(Root))
        {
            return results;
        }

        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            if (!FolderNamePattern().IsMatch(Path.GetFileName(dir)) || IsLink(dir))
            {
                continue;
            }

            var marker = ReadMarker(dir);
            if (marker is null || marker.KeepForever || marker.ExpiresAt is null || marker.ExpiresAt > now)
            {
                continue;
            }

            try
            {
                DeleteTree(dir);
                results.Add(new QuarantineCleanupEntry(marker.ItemId, dir, true, null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                results.Add(new QuarantineCleanupEntry(marker.ItemId, dir, false, ex.Message));
            }
        }

        return results;
    }

    private static bool IsLink(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Deletes a folder tree without following links: a link is removed itself, its target stays.</summary>
    private static void DeleteTree(string dir)
    {
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (entry is DirectoryInfo link)
                {
                    link.Delete(recursive: false);
                }
                else
                {
                    entry.Delete();
                }

                continue;
            }

            if (entry is DirectoryInfo sub)
            {
                DeleteTree(sub.FullName);
                continue;
            }

            entry.Attributes = FileAttributes.Normal;
            entry.Delete();
        }

        var self = new DirectoryInfo(dir);
        if (self.Attributes.HasFlag(FileAttributes.ReadOnly))
        {
            self.Attributes &= ~FileAttributes.ReadOnly;
        }

        self.Delete(recursive: false);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
