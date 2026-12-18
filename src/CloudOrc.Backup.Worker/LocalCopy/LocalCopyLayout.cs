using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CloudOrc.Backup.Worker.LocalCopy;

/// <summary>
/// Folder layout of one local copy ("Download to my computer"):
/// <code>
/// &lt;target&gt;\.cloudorc-localcopy.json      which copy this folder belongs to + last download
/// &lt;target&gt;\.kopiaignore                  keeps the copy out of this computer's own backup
/// &lt;target&gt;\Latest\&lt;item&gt;\...             mode "latest": one copy, kept up to date
/// &lt;target&gt;\2026-12-18_2300\&lt;item&gt;\...    mode "dated": one folder per download (last N kept)
/// &lt;target&gt;\2026-12-18_2300.partial\...    a dated download still in progress (resumed next time)
/// </code>
/// Every copy folder holds a <see cref="CopyMarkerFileName"/>; the agent only ever deletes folders that carry
/// the marker of the SAME copy, so nothing the customer put there is ever removed.
/// </summary>
public static partial class LocalCopyLayout
{
    public const string RootMarkerFileName = ".cloudorc-localcopy.json";
    public const string CopyMarkerFileName = ".cloudorc-copy.json";
    public const string IgnoreFileName = ".kopiaignore";
    public const string LatestFolderName = "Latest";
    public const string PartialSuffix = ".partial";

    public const string StateInProgress = "in-progress";
    public const string StateComplete = "complete";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Folder name of a dated copy, in the computer's local time (e.g. "2026-12-18_2300").</summary>
    public static string DatedFolderName(DateTimeOffset pointTime) =>
        pointTime.ToLocalTime().ToString("yyyy-MM-dd_HHmm", CultureInfo.InvariantCulture);

    public static bool IsDatedFolderName(string name) => DatedNamePattern().IsMatch(name);

    public static bool IsPartialFolderName(string name) =>
        name.EndsWith(PartialSuffix, StringComparison.Ordinal) && IsDatedFolderName(name[..^PartialSuffix.Length]);

    public static CopyMarker? ReadCopyMarker(string folder) => Read<CopyMarker>(Path.Combine(folder, CopyMarkerFileName));

    public static void WriteCopyMarker(string folder, CopyMarker marker) => Write(Path.Combine(folder, CopyMarkerFileName), marker);

    public static RootMarker? ReadRootMarker(string target) => Read<RootMarker>(Path.Combine(target, RootMarkerFileName));

    public static void WriteRootMarker(string target, RootMarker marker) => Write(Path.Combine(target, RootMarkerFileName), marker);

    /// <summary>"*" in a .kopiaignore file: Kopia (this agent's engine) skips the whole folder when this computer is backed up.</summary>
    public static void EnsureIgnoreFile(string target)
    {
        var path = Path.Combine(target, IgnoreFileName);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, "# CloudOrc: downloaded copies of a server backup - never backed up again from this computer.\n*\n");
        }
    }

    /// <summary>Complete dated copies of <paramref name="copyId"/>, oldest first.</summary>
    public static IReadOnlyList<string> CompleteDatedCopies(string target, string copyId) =>
        SubFolders(target)
            .Where(d => IsDatedFolderName(Path.GetFileName(d)) && ReadCopyMarker(d) is { State: StateComplete } m && m.CopyId == copyId)
            .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal)
            .ToList();

    /// <summary>Unfinished dated downloads of <paramref name="copyId"/>.</summary>
    public static IReadOnlyList<string> PartialCopies(string target, string copyId) =>
        SubFolders(target)
            .Where(d => IsPartialFolderName(Path.GetFileName(d)) && ReadCopyMarker(d) is { } m && m.CopyId == copyId)
            .ToList();

    private static IEnumerable<string> SubFolders(string target)
    {
        if (!Directory.Exists(target))
        {
            return [];
        }

        return new DirectoryInfo(target).EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 })
            .Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .Select(d => d.FullName);
    }

    private static T? Read<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024)
            {
                return null;
            }

            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void Write<T>(string path, T value)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Json));
        File.Move(temp, path, overwrite: true);
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}_\d{4}$", RegexOptions.CultureInvariant)]
    private static partial Regex DatedNamePattern();
}

/// <summary>Marker inside "Latest" or a dated folder.</summary>
public sealed class CopyMarker
{
    [JsonPropertyName("product")] public string Product { get; init; } = "CloudOrc local copy";
    [JsonPropertyName("copyId")] public required string CopyId { get; init; }
    [JsonPropertyName("runId")] public string? RunId { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("label")] public string? Label { get; init; }
    [JsonPropertyName("pointTime")] public DateTimeOffset? PointTime { get; init; }
    [JsonPropertyName("recoveryPointIds")] public IReadOnlyList<string> RecoveryPointIds { get; init; } = [];
    [JsonPropertyName("items")] public IReadOnlyList<string> Items { get; init; } = [];
    [JsonPropertyName("startedAt")] public DateTimeOffset? StartedAt { get; init; }
    [JsonPropertyName("completedAt")] public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>Marker in the copy's own folder.</summary>
public sealed class RootMarker
{
    [JsonPropertyName("product")] public string Product { get; init; } = "CloudOrc local copy";
    [JsonPropertyName("copyId")] public required string CopyId { get; init; }
    [JsonPropertyName("label")] public string? Label { get; init; }
    [JsonPropertyName("mode")] public string? Mode { get; init; }
    [JsonPropertyName("lastRunId")] public string? LastRunId { get; init; }
    [JsonPropertyName("lastPointTime")] public DateTimeOffset? LastPointTime { get; init; }
    [JsonPropertyName("lastCompletedAt")] public DateTimeOffset? LastCompletedAt { get; init; }
    [JsonPropertyName("lastFolder")] public string? LastFolder { get; init; }
    [JsonPropertyName("note")] public string Note { get; init; } = "Downloaded by the CloudOrc Backup Agent. Do not put your own files in the Latest or dated folders - they are replaced on every download.";
}
