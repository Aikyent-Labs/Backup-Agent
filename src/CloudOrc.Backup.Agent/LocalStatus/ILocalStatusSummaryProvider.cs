namespace CloudOrc.Backup.Agent.LocalStatus;

/// <summary>
/// Optional: replaces the backup "protection" line of the local status (tray / <c>status</c> CLI) for an
/// agent built from this core whose job is something else (the AikySpace Sync PC agent).
/// </summary>
public interface ILocalStatusSummaryProvider
{
    string? Summary();
}
