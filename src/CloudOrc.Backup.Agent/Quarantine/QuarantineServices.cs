using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Identity;
using CloudOrc.Backup.Agent.Commands;
using CloudOrc.Backup.Agent.DurableQueue;
using CloudOrc.Backup.Agent.Transport;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CloudOrc.Backup.Agent.Quarantine;

/// <summary>Lifecycle event types the backend understands (backupV2/security/quarantine.service.js).</summary>
public static class QuarantineEventTypes
{
    public const string Deleted = "backup.quarantine.deleted";
    public const string DeleteFailed = "backup.quarantine.delete_failed";
}

/// <summary>
/// Every 6 hours (first pass 3 minutes after start): deletes quarantine folders whose date has passed and
/// reports each one to the backend through the durable outbox (delivered when the computer is online).
/// </summary>
public sealed class QuarantineCleanupService(
    QuarantineFolders folders,
    OutboxStore outbox,
    OutboxDispatcherService dispatcher,
    AgentIdentity identity,
    TimeProvider time,
    ILogger<QuarantineCleanupService> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(FirstRun, time, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                RunOnce();
                await Task.Delay(Interval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public IReadOnlyList<QuarantineCleanupEntry> RunOnce()
    {
        try
        {
            var now = time.GetUtcNow();
            var results = folders.CleanupExpired(now);
            foreach (var r in results)
            {
                Report(r, now);
                if (r.Deleted)
                {
                    logger.LogInformation("Quarantine folder {Folder} deleted (its keep period has passed).", r.Folder);
                }
                else
                {
                    logger.LogWarning("Quarantine folder {Folder} could not be deleted: {Error}", r.Folder, r.Error);
                }
            }

            if (results.Count > 0)
            {
                dispatcher.Wake();
            }

            return results;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Quarantine cleanup failed; will retry later.");
            return [];
        }
    }

    private void Report(QuarantineCleanupEntry r, DateTimeOffset now)
    {
        // One "deleted" event per folder (the id makes a retry harmless); failures once per pass.
        var evt = new AgentLifecycleEvent
        {
            EventId = r.Deleted ? $"quarantine-deleted-{r.ItemId}" : $"quarantine-failed-{r.ItemId}-{now:yyyyMMddHH}",
            EventType = r.Deleted ? QuarantineEventTypes.Deleted : QuarantineEventTypes.DeleteFailed,
            EndpointId = identity.AgentId,
            OccurredAt = now,
            Data = new Dictionary<string, string?>
            {
                ["item_id"] = r.ItemId,
                ["folder"] = r.Folder,
                ["reason"] = "expired",
                ["deleted_at"] = r.Deleted ? now.ToString("O") : null,
                ["error"] = r.Error,
            },
        };
        outbox.Enqueue(new OutboxItem
        {
            EventId = evt.EventId,
            Kind = OutboxKinds.AgentEvent,
            Route = ControlPlaneRoutes.AgentEvents,
            Payload = JsonSerializer.Serialize(evt, BackendApiClient.SnakeCaseJson),
            IsTerminal = false,
        }, now);
    }
}

/// <summary>backup.quarantine.update - writes the delete date (or "keep") into one quarantine folder.</summary>
public sealed class QuarantineUpdateHandler(QuarantineFolders folders, TimeProvider time) : ITypedCommandHandler
{
    public string CommandType => BackupCommandTypes.QuarantineUpdate;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<QuarantineUpdateParameters>();
        var result = folders.WriteMarker(p?.Folder, p?.ItemId, p?.ExpiresAt, p?.KeepForever ?? false, time.GetUtcNow());
        return Task.FromResult(result.Ok
            ? new TypedCommandAcceptance
            {
                Accepted = true,
                Message = p!.KeepForever ? "Quarantine folder kept until deleted by hand." : $"Quarantine folder will be deleted after {p.ExpiresAt:O}.",
            }
            : TypedCommandDispatcher.Rejected(result.ReasonCode!, result.Message!));
    }
}

/// <summary>backup.quarantine.delete - deletes one quarantine folder now.</summary>
public sealed class QuarantineDeleteHandler(QuarantineFolders folders, ILogger<QuarantineDeleteHandler> logger) : ITypedCommandHandler
{
    public string CommandType => BackupCommandTypes.QuarantineDelete;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<QuarantineDeleteParameters>();
        var result = folders.Delete(p?.Folder, p?.ItemId);
        if (result.Ok)
        {
            logger.LogInformation("Quarantine folder {Folder} deleted on request.", p!.Folder);
            return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = "Quarantine folder deleted." });
        }

        return Task.FromResult(TypedCommandDispatcher.Rejected(result.ReasonCode!, result.Message!));
    }
}
