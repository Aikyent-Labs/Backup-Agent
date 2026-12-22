using CloudOrc.Agent.Contracts.Sync;
using CloudOrc.Backup.Agent.LocalStatus;

namespace CloudOrc.Backup.Agent.Sync;

/// <summary>The one status line the PC shows (tray / <c>aikyspace-sync status</c>): what sync is doing now.</summary>
public sealed class SyncLocalSummary(SyncStore store, SyncCoordinator coordinator) : ILocalStatusSummaryProvider
{
    public string? Summary()
    {
        var roots = store.Roots();
        return Describe(roots, coordinator.LiveStates, id => store.Problems(id, 1).Total);
    }

    internal static string Describe(IReadOnlyList<SyncRootRecord> roots, IReadOnlyDictionary<string, string> live, Func<string, int> problemCount)
    {
        if (roots.Count == 0)
        {
            return "No folder chosen for sync yet - choose folders in AikySpace";
        }

        var states = roots.Select(r => live.TryGetValue(r.RootId, out var s) ? s : r.State).ToList();
        var problems = roots.Sum(r => problemCount(r.RootId));
        var folders = roots.Count == 1 ? "1 folder" : $"{roots.Count} folders";
        var tail = problems > 0 ? $" - {problems} file(s) need attention" : "";

        string Is(string state) => states.Contains(state) ? state : "";
        var headline =
            Is(SyncStates.Revoked) != "" ? "Sync stopped by AikySpace (access removed)"
            : Is(SyncStates.Uploading) != "" ? "Uploading"
            : Is(SyncStates.Scanning) != "" ? "Checking files"
            : Is(SyncStates.PausedBattery) != "" ? "Paused - on battery, continues when plugged in"
            : states.All(s => s == SyncStates.PausedPolicy) ? "Paused"
            : Is(SyncStates.WaitingNetwork) != "" ? "Waiting for internet"
            : Is(SyncStates.QuotaBlocked) != "" ? "AikySpace storage is full"
            : Is(SyncStates.InvalidRoot) != "" ? "A synced folder is missing or not allowed"
            : Is(SyncStates.RetryBackoff) != "" || Is(SyncStates.FileLocked) != "" ? "Will retry shortly"
            : "Up to date";
        return $"{headline} ({folders}){tail}";
    }
}
