using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Identity;
using CloudOrc.Backup.Agent.Backup;
using CloudOrc.Backup.Agent.DurableQueue;

namespace CloudOrc.Backup.Agent.Commands;

/// <summary>backup.policy.apply - stores the backend-resolved effective policy (§11 backup_assignment).</summary>
public sealed class PolicyApplyHandler(
    BackupPolicyStore policies,
    BackupSchedulerService scheduler,
    AgentIdentity identity,
    TimeProvider time) : ITypedCommandHandler
{
    public string CommandType => BackupCommandTypes.PolicyApply;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var policy = context.Parameters<PolicyApplyParameters>()?.Policy;
        var errors = BackupPolicyValidator.Validate(policy);
        if (errors.Count > 0)
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(BackupReasonCodes.PolicyInvalid, string.Join(" ", errors.Take(5))));
        }

        var existing = policies.Get(policy!.PolicyId);
        if (existing is not null && existing.PolicyVersionId == policy.PolicyVersionId && existing.EffectiveHash == policy.EffectiveHash)
        {
            return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = "Policy version already applied." });
        }

        var now = time.GetUtcNow();
        policies.Upsert(policy, now);

        // A brand-new policy (or a changed schedule) must not "catch up" a slot that passed before
        // it was applied - the first run is the next slot from now.
        if (existing is null || !SameSchedule(existing.Schedule, policy.Schedule))
        {
            var offset = ScheduleCalculator.StableOffset(identity.AgentId, policy.PolicyId, policy.Schedule.WindowMinutes);
            var latest = ScheduleCalculator.LatestSlotAtOrBefore(policy.Schedule, now - offset, ScheduleCalculator.ResolveZone(policy.Schedule));
            if (latest is not null)
            {
                policies.SetLastSlot(policy.PolicyId, latest.Value);
            }
        }

        scheduler.Wake();
        return Task.FromResult(new TypedCommandAcceptance
        {
            Accepted = true,
            Message = $"Policy {policy.PolicyId} version {policy.PolicyVersionId} applied."
        });
    }

    private static bool SameSchedule(BackupSchedule a, BackupSchedule b) =>
        a.Kind == b.Kind && a.IntervalHours == b.IntervalHours && a.WindowMinutes == b.WindowMinutes && a.TimeZoneId == b.TimeZoneId
        && a.TimesOfDay.SequenceEqual(b.TimesOfDay) && a.DaysOfWeek.SequenceEqual(b.DaysOfWeek);
}

/// <summary>backup.policy.remove - stops scheduling and cancels that policy's pending runs.</summary>
public sealed class PolicyRemoveHandler(BackupPolicyStore policies, BackupJobStore jobs, BackupJobCoordinator coordinator) : ITypedCommandHandler
{
    public string CommandType => BackupCommandTypes.PolicyRemove;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var policyId = context.Parameters<PolicyRemoveParameters>()?.PolicyId;
        if (!BackupPolicyValidator.IsSafeId(policyId))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(BackupReasonCodes.PolicyInvalid, "policyId is required."));
        }

        var removed = policies.Remove(policyId!);
        foreach (var job in jobs.GetRecent(500).Where(j => j.PolicyId == policyId && !BackupJobStates.IsTerminal(j.State)))
        {
            if (jobs.RequestCancel(job.JobId))
            {
                coordinator.Cancel(job.JobId);
            }
        }

        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = removed ? "Policy removed." : "Policy was not applied." });
    }
}

/// <summary>backup.run - on-demand backup; the backend-issued jobId is the idempotency key.</summary>
public sealed class BackupRunHandler(BackupPolicyStore policies, BackupJobStore jobs, BackupJobCoordinator coordinator, TimeProvider time) : ITypedCommandHandler
{
    public string CommandType => BackupCommandTypes.Run;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<BackupRunParameters>();
        if (!BackupPolicyValidator.IsSafeId(p?.JobId) || !BackupPolicyValidator.IsSafeId(p?.PolicyId))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(BackupReasonCodes.PolicyInvalid, "jobId and policyId are required."));
        }

        var policy = policies.Get(p!.PolicyId!);
        if (policy is null || !policy.Enabled)
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(BackupReasonCodes.PolicyNotFound, "That policy is not applied to this endpoint."));
        }

        var now = time.GetUtcNow();
        var (job, _) = jobs.CreateIfAbsent(new BackupJobRecord
        {
            JobId = p.JobId!,
            Kind = BackupJobKinds.Backup,
            PolicyId = policy.PolicyId,
            PolicyVersionId = policy.PolicyVersionId,
            IdempotencyKey = $"run:{p.JobId}",
            CorrelationId = context.CorrelationId ?? context.CommandId,
            State = BackupJobStates.Queued,
            NotBefore = now,
            MaxAttempts = policy.MaxAttempts,
            RepositoryId = policy.Repository.RepositoryId,
            Engine = policy.Repository.Engine,
            SpecJson = new JobSpecData
            {
                PolicyEffectiveHash = policy.EffectiveHash,
                Reason = p.Reason ?? "on-demand",
                Actor = context.Actor,
                ResourceProfile = OnDemandProfile(p.ResourceProfile, policy.ResourceProfile),
                BackupMode = BackupModes.IsKnown(p.BackupMode) ? p.BackupMode : null
            }.ToJson(),
            CreatedAt = now
        });

        coordinator.Wake();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, JobId = job.JobId, Message = $"Backup job {job.State.ToLowerInvariant()}." });
    }

    /// <summary>Requested profile if valid, else the policy's - but never below Balanced for a manual run.</summary>
    internal static string OnDemandProfile(string? requested, string policyProfile)
    {
        if (requested is ResourceProfileNames.Eco or ResourceProfileNames.Balanced or ResourceProfileNames.Throughput)
        {
            return requested;
        }

        return policyProfile == ResourceProfileNames.Eco ? ResourceProfileNames.Balanced : policyProfile;
    }
}

/// <summary>backup.cancel - cancels a queued or running job of any kind.</summary>
public sealed class JobCancelHandler(BackupJobStore jobs, BackupJobCoordinator coordinator) : ITypedCommandHandler
{
    public string CommandType => BackupCommandTypes.Cancel;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var jobId = context.Parameters<JobCancelParameters>()?.JobId;
        if (!BackupPolicyValidator.IsSafeId(jobId))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(BackupReasonCodes.PolicyInvalid, "jobId is required."));
        }

        var job = jobs.Get(jobId!);
        if (job is null)
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected("JOB_NOT_FOUND", "No such job on this endpoint."));
        }

        if (BackupJobStates.IsTerminal(job.State))
        {
            return Task.FromResult(new TypedCommandAcceptance { Accepted = true, JobId = job.JobId, Message = $"Job already {job.State}." });
        }

        jobs.RequestCancel(job.JobId);
        coordinator.Cancel(job.JobId);
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, JobId = job.JobId, Message = "Cancellation requested." });
    }
}

/// <summary>backup.verify - engine-native verification of an existing recovery point.</summary>
public sealed class VerifyHandler(BackupJobStore jobs, BackupJobCoordinator coordinator, TimeProvider time) : ITypedCommandHandler
{
    public string CommandType => BackupCommandTypes.Verify;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<VerifyParameters>();
        if (p is null || !BackupPolicyValidator.IsSafeId(p.JobId) || !BackupPolicyValidator.IsSafeId(p.RepositoryId)
            || p.Engine is not (BackupEngineNames.Kopia or BackupEngineNames.Restic) || !IsEngineSnapshotId(p.EngineSnapshotId)
            || p.VerifyFilesPercent is < 0 or > 100)
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(BackupReasonCodes.PolicyInvalid,
                "jobId, repositoryId, engine, engineSnapshotId and verifyFilesPercent (0-100) are required."));
        }

        var job = CreateJob(jobs, context, BackupJobKinds.Verify, p.JobId!, p.RepositoryId!, p.Engine!, new JobSpecData { Verify = p, Actor = context.Actor }, time);
        coordinator.Wake();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, JobId = job.JobId, Message = "Verification queued." });
    }

    internal static bool IsEngineSnapshotId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 128 && id.All(char.IsAsciiLetterOrDigit);

    internal static BackupJobRecord CreateJob(BackupJobStore jobs, TypedCommandContext context, string kind, string jobId, string repositoryId, string engine, JobSpecData spec, TimeProvider time)
    {
        var now = time.GetUtcNow();
        return jobs.CreateIfAbsent(new BackupJobRecord
        {
            JobId = jobId,
            Kind = kind,
            IdempotencyKey = $"{kind}:{jobId}",
            CorrelationId = context.CorrelationId ?? context.CommandId,
            State = BackupJobStates.Queued,
            NotBefore = now,
            MaxAttempts = 3,
            RepositoryId = repositoryId,
            Engine = engine,
            SpecJson = spec.ToJson(),
            CreatedAt = now
        }).Job;
    }
}

/// <summary>backup.maintenance - throttled retention prune / compaction (§7, §9 immutability caution).</summary>
public sealed class MaintenanceHandler(BackupJobStore jobs, BackupJobCoordinator coordinator, TimeProvider time) : ITypedCommandHandler
{
    public string CommandType => BackupCommandTypes.Maintenance;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<MaintenanceParameters>();
        if (p is null || !BackupPolicyValidator.IsSafeId(p.JobId) || !BackupPolicyValidator.IsSafeId(p.RepositoryId)
            || p.Engine is not (BackupEngineNames.Kopia or BackupEngineNames.Restic)
            || (p.PolicyId is not null && !BackupPolicyValidator.IsSafeId(p.PolicyId)))
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(BackupReasonCodes.PolicyInvalid, "jobId, repositoryId and engine are required."));
        }

        var job = VerifyHandler.CreateJob(jobs, context, BackupJobKinds.Maintenance, p.JobId!, p.RepositoryId!, p.Engine!,
            new JobSpecData { Maintenance = p, Actor = context.Actor }, time);
        coordinator.Wake();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, JobId = job.JobId, Message = "Maintenance queued." });
    }
}

/// <summary>
/// restore.execute - only ever sent after the backend's approval workflow (§5 Restore drawer,
/// §10 "Restore is separately authorized"). The agent independently re-validates the target and
/// every selected path (§10 path traversal / symlink escape) - the worker checks again on disk.
/// </summary>
public sealed class RestoreExecuteHandler(BackupJobStore jobs, BackupJobCoordinator coordinator, TimeProvider time) : ITypedCommandHandler
{
    public string CommandType => BackupCommandTypes.RestoreExecute;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<RestoreExecuteParameters>();
        var error = Validate(p);
        if (error is not null)
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(BackupReasonCodes.RestoreTargetInvalid, error));
        }

        var job = VerifyHandler.CreateJob(jobs, context, BackupJobKinds.Restore, p!.RestoreJobId!, p.RepositoryId!, p.Engine!,
            new JobSpecData { Restore = p, Actor = context.Actor }, time);
        coordinator.Wake();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, JobId = job.JobId, Message = "Restore queued." });
    }

    public static string? Validate(RestoreExecuteParameters? p)
    {
        if (p is null || !BackupPolicyValidator.IsSafeId(p.RestoreJobId) || !BackupPolicyValidator.IsSafeId(p.RepositoryId)
            || !BackupPolicyValidator.IsSafeId(p.RecoveryPointId) || p.Engine is not (BackupEngineNames.Kopia or BackupEngineNames.Restic)
            || !VerifyHandler.IsEngineSnapshotId(p.EngineSnapshotId))
        {
            return "restoreJobId, recoveryPointId, repositoryId, engine and engineSnapshotId are required.";
        }

        // Database recovery points are identified by their server's logical path ("mssql://host/SQLEXPRESS").
        var isDatabaseRoot = p.Database is not null && IsLogicalDatabasePath(p.SourceRoot);
        if (!isDatabaseRoot && !BackupPolicyValidator.IsAllowedLocalPath(p.SourceRoot))
        {
            return "sourceRoot must be an absolute local path.";
        }

        if (DatabaseRestoreModes.Validate(p.Database) is { } databaseError)
        {
            return databaseError;
        }

        if (p.TargetKind is not (RestoreTargetKinds.Original or RestoreTargetKinds.Alternate))
        {
            return "targetKind must be 'original' or 'alternate'.";
        }

        if (p.TargetKind == RestoreTargetKinds.Alternate && !BackupPolicyValidator.IsAllowedLocalPath(p.TargetPath))
        {
            return "targetPath must be an absolute local path for an alternate restore.";
        }

        if (p.Mode is not (RestoreModes.Overwrite or RestoreModes.Rename or RestoreModes.SkipExisting))
        {
            return "mode must be 'overwrite', 'rename' or 'skip-existing'.";
        }

        if (p.Selection.Count > 10_000)
        {
            return "At most 10000 selected paths per restore.";
        }

        foreach (var item in p.Selection)
        {
            if (!IsSafeRelativePath(item))
            {
                return $"Selected path '{(item.Length > 60 ? item[..60] : item)}' is not a safe relative path.";
            }
        }

        return null;
    }

    /// <summary>"postgresql://", "mysql://" or "mssql://" + 1-1024 printable characters.</summary>
    public static bool IsLogicalDatabasePath(string? path) =>
        path is { Length: > 8 and <= 1024 } && !path.Any(char.IsControl)
        && (path.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("mysql://", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("mssql://", StringComparison.OrdinalIgnoreCase));

    public static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || Path.IsPathRooted(path) || path.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || path.Any(char.IsControl))
        {
            return false;
        }

        return path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).All(s => s is not (".." or "."));
    }
}

/// <summary>
/// localcopy.execute - "Download to my computer". The backend only sends it for a copy set up by the
/// customer, with a read-only grant to the server's backup. The agent checks the local folder again
/// (absolute, not a system folder, not a drive root); the worker checks it once more on disk.
/// </summary>
public sealed class LocalCopyExecuteHandler(BackupJobStore jobs, BackupJobCoordinator coordinator, TimeProvider time) : ITypedCommandHandler
{
    public string CommandType => BackupCommandTypes.LocalCopyExecute;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<LocalCopyParameters>();
        var error = Validate(p);
        if (error is not null)
        {
            return Task.FromResult(TypedCommandDispatcher.Rejected(BackupReasonCodes.LocalTargetInvalid, error));
        }

        var job = VerifyHandler.CreateJob(jobs, context, BackupJobKinds.LocalCopy, p!.RunId!, p.RepositoryId!, p.Engine!,
            new JobSpecData { LocalCopy = p, Actor = context.Actor }, time);
        coordinator.Wake();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, JobId = job.JobId, Message = "Download queued." });
    }

    public const int MaxItems = 64;

    public static string? Validate(LocalCopyParameters? p)
    {
        if (p is null || !BackupPolicyValidator.IsSafeId(p.RunId) || !BackupPolicyValidator.IsSafeId(p.CopyId)
            || !BackupPolicyValidator.IsSafeId(p.RepositoryId) || p.Engine is not BackupEngineNames.Kopia)
        {
            return "runId, copyId, repositoryId and engine (kopia) are required.";
        }

        if (!IsAllowedTargetFolder(p.TargetFolder))
        {
            return "targetFolder must be an absolute folder on this computer (not a drive root).";
        }

        if (p.Mode is not (LocalCopyModes.Latest or LocalCopyModes.Dated))
        {
            return "mode must be 'latest' or 'dated'.";
        }

        if (p.KeepCount is < 1 or > 60)
        {
            return "keepCount must be 1-60.";
        }

        if (p.MaxDownloadBytesPerSecond is not null and < 64 * 1024)
        {
            return "maxDownloadBytesPerSecond must be at least 65536 (or empty for no limit).";
        }

        if (p.EstimatedBytes is < 0)
        {
            return "estimatedBytes cannot be negative.";
        }

        if (p.Items.Count is 0 or > MaxItems)
        {
            return $"items must hold 1-{MaxItems} backed-up folders.";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selected = 0;
        foreach (var item in p.Items)
        {
            if (!BackupPolicyValidator.IsSafeId(item.RecoveryPointId) || !VerifyHandler.IsEngineSnapshotId(item.EngineSnapshotId))
            {
                return "Every item needs recoveryPointId and engineSnapshotId.";
            }

            // A server path: only shown and recorded, never opened on this computer.
            if (string.IsNullOrWhiteSpace(item.SourceRoot) || item.SourceRoot.Length > 1024 || item.SourceRoot.Any(char.IsControl))
            {
                return "Every item needs its server folder (sourceRoot).";
            }

            if (!IsSafeFolderName(item.Name) || !names.Add(item.Name!))
            {
                return $"Item name '{Trim(item.Name)}' must be a unique plain folder name.";
            }

            selected += item.Selection.Count;
            if (selected > 10_000)
            {
                return "At most 10000 selected paths per download.";
            }

            foreach (var path in item.Selection)
            {
                if (!RestoreExecuteHandler.IsSafeRelativePath(path))
                {
                    return $"Selected path '{Trim(path)}' is not a safe relative path.";
                }
            }
        }

        return null;
    }

    /// <summary>Absolute local path of THIS operating system, and at least one folder below the drive / file system root.</summary>
    public static bool IsAllowedTargetFolder(string? path)
    {
        if (!BackupPolicyValidator.IsAllowedLocalPath(path))
        {
            return false;
        }

        var root = Path.GetPathRoot(path!) ?? "";
        return path!.Length > root.Length && path[root.Length..].Trim('\\', '/').Length > 0;
    }

    /// <summary>One folder name that is valid on Windows, Linux and macOS.</summary>
    public static bool IsSafeFolderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || name is "." or ".." || name.Any(char.IsControl)
            || name.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']) >= 0 || name.EndsWith('.') || name.EndsWith(' ') || name.StartsWith(' '))
        {
            return false;
        }

        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL") && !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsAsciiDigit(stem[3]));
    }

    private static string Trim(string? value) => value is null ? "" : value.Length > 60 ? value[..60] : value;
}
