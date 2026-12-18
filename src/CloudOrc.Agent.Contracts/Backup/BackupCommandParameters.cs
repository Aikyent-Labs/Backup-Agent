using System.Text.Json.Serialization;

namespace CloudOrc.Agent.Contracts.Backup;

/// <summary>
/// The COMMAND envelope for typed commands. Same outer shape as <see cref="Protocol.CommandMessage"/>
/// (type/commandId/correlationId/commandType/createdAt) plus a version and a typed parameter object,
/// so the existing gateway only needs to fill <see cref="Parameters"/> with a different shape.
/// </summary>
public sealed class TypedCommandMessage<TParameters> where TParameters : class
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = Protocol.ProtocolMessageTypes.Command;

    [JsonPropertyName("commandId")]
    public required string CommandId { get; init; }

    [JsonPropertyName("correlationId")]
    public string? CorrelationId { get; init; }

    [JsonPropertyName("commandType")]
    public required string CommandType { get; init; }

    /// <summary>Command schema version (§10 "versioned"). Agent rejects unknown majors.</summary>
    [JsonPropertyName("commandVersion")]
    public string CommandVersion { get; init; } = BackupSchema.Version;

    [JsonPropertyName("createdAt")]
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>Who requested it (portal user / scheduler), echoed into audit events.</summary>
    [JsonPropertyName("actor")]
    public string? Actor { get; init; }

    [JsonPropertyName("parameters")]
    public TParameters? Parameters { get; init; }

    /// <summary>When the backend issued (and signed) the command - bounds replay of a captured command.</summary>
    [JsonPropertyName("issuedAt")]
    public DateTimeOffset? IssuedAt { get; init; }

    /// <summary>Base64 DER ECDSA-SHA256 signature over <see cref="CommandSigning.BuildPayload"/> (§10 "signed").</summary>
    [JsonPropertyName("signature")]
    public string? Signature { get; init; }
}

/// <summary>
/// Canonical signed payload of a typed command (§10 "All commands typed, signed/authenticated").
/// The backend signs it with its command-signing key; the agent verifies it with the public key it
/// received at enrollment. The parameters are bound by the SHA-256 of their exact JSON text as sent.
/// Changing this format is a protocol break.
/// </summary>
public static class CommandSigning
{
    public static string BuildPayload(string commandId, string commandType, string commandVersion, DateTimeOffset issuedAt, string parametersSha256Hex) =>
        $"cloudorc-command|v1|{commandId}|{commandType}|{commandVersion}|{issuedAt.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}|{parametersSha256Hex.ToLowerInvariant()}";
}

public sealed class PolicyApplyParameters
{
    [JsonPropertyName("policy")]
    public BackupPolicyDocument? Policy { get; init; }
}

public sealed class PolicyRemoveParameters
{
    [JsonPropertyName("policyId")]
    public string? PolicyId { get; init; }
}

public sealed class BackupRunParameters
{
    /// <summary>Backend-issued job id - the agent uses it as the job's idempotency key.</summary>
    [JsonPropertyName("jobId")]
    public string? JobId { get; init; }

    [JsonPropertyName("policyId")]
    public string? PolicyId { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    /// <summary>
    /// Optional profile for this one run (eco|balanced|throughput). A person pressing "Back up now"
    /// is waiting for the result, so on-demand runs default to at least Balanced; the adaptive
    /// governor still slows the job down whenever the server is busy (§7).
    /// </summary>
    [JsonPropertyName("resourceProfile")]
    public string? ResourceProfile { get; init; }

    /// <summary>Optional backup type for this one run: "full" or "incremental" (default: the policy's).</summary>
    [JsonPropertyName("backupMode")]
    public string? BackupMode { get; init; }
}

public sealed class JobCancelParameters
{
    [JsonPropertyName("jobId")]
    public string? JobId { get; init; }
}

public sealed class VerifyParameters
{
    [JsonPropertyName("jobId")]
    public string? JobId { get; init; }

    [JsonPropertyName("repositoryId")]
    public string? RepositoryId { get; init; }

    [JsonPropertyName("engine")]
    public string? Engine { get; init; }

    [JsonPropertyName("engineSnapshotId")]
    public string? EngineSnapshotId { get; init; }

    [JsonPropertyName("verifyFilesPercent")]
    public double VerifyFilesPercent { get; init; } = 5;
}

public sealed class MaintenanceParameters
{
    [JsonPropertyName("jobId")]
    public string? JobId { get; init; }

    [JsonPropertyName("repositoryId")]
    public string? RepositoryId { get; init; }

    [JsonPropertyName("engine")]
    public string? Engine { get; init; }

    /// <summary>Policy whose retention to enforce (Restic forget) - optional for Kopia.</summary>
    [JsonPropertyName("policyId")]
    public string? PolicyId { get; init; }

    /// <summary>Full (data-deleting) maintenance vs quick index maintenance.</summary>
    [JsonPropertyName("full")]
    public bool Full { get; init; } = true;
}

/// <summary>
/// §5/§10: restore is separately authorized - the backend only sends this after approval.
/// The agent still re-validates the target and every selected path locally.
/// </summary>
public sealed class RestoreExecuteParameters
{
    [JsonPropertyName("restoreJobId")]
    public string? RestoreJobId { get; init; }

    [JsonPropertyName("recoveryPointId")]
    public string? RecoveryPointId { get; init; }

    [JsonPropertyName("repositoryId")]
    public string? RepositoryId { get; init; }

    [JsonPropertyName("engine")]
    public string? Engine { get; init; }

    [JsonPropertyName("engineSnapshotId")]
    public string? EngineSnapshotId { get; init; }

    /// <summary>The source root path the snapshot was taken of (e.g. D:\Tally\Data).</summary>
    [JsonPropertyName("sourceRoot")]
    public string? SourceRoot { get; init; }

    /// <summary>Paths relative to <see cref="SourceRoot"/>; empty = whole snapshot.</summary>
    [JsonPropertyName("selection")]
    public IReadOnlyList<string> Selection { get; init; } = [];

    /// <summary>"original" (restore over SourceRoot) or "alternate" (TargetPath).</summary>
    [JsonPropertyName("targetKind")]
    public string TargetKind { get; init; } = RestoreTargetKinds.Alternate;

    [JsonPropertyName("targetPath")]
    public string? TargetPath { get; init; }

    /// <summary>"overwrite", "rename" (restore beside, never touching existing files) or "skip-existing".</summary>
    [JsonPropertyName("mode")]
    public string Mode { get; init; } = RestoreModes.Rename;

    [JsonPropertyName("idempotencyKey")]
    public string? IdempotencyKey { get; init; }

    /// <summary>PostgreSQL recovery points: put the dump in a folder, or restore it into a NEW database.</summary>
    [JsonPropertyName("database")]
    public DatabaseRestoreSpec? Database { get; init; }

    [JsonPropertyName("approvedBy")]
    public string? ApprovedBy { get; init; }

    /// <summary>
    /// Backup security: infected files (relative to <see cref="SourceRoot"/>) the server left out. The
    /// agent refuses a restore whose selection would still bring one of them back.
    /// </summary>
    [JsonPropertyName("skipPaths")]
    public IReadOnlyList<string> SkipPaths { get; init; } = [];

    /// <summary>
    /// Backup security: an administrator let an infected file out for investigation. Only an
    /// "alternate" target is accepted, and every restored file is marked as unsafe (Windows: from the
    /// internet; Linux/macOS: not executable).
    /// </summary>
    [JsonPropertyName("quarantine")]
    public bool Quarantine { get; init; }
}

/// <summary>
/// localcopy.execute - "Download to my computer": copies a CloudOrc server's backup (read-only) into a
/// folder on this computer. <see cref="TargetFolder"/> is the copy's own folder (e.g.
/// D:\CloudOrc Backups\Server 1); the agent writes "Latest" (one copy kept up to date) or one dated
/// folder per download inside it and never touches anything else there.
/// </summary>
public sealed class LocalCopyParameters
{
    /// <summary>Backend run id (one per download) - also the job id.</summary>
    [JsonPropertyName("runId")]
    public string? RunId { get; init; }

    /// <summary>The setup ("copy") this run belongs to; written into the marker files.</summary>
    [JsonPropertyName("copyId")]
    public string? CopyId { get; init; }

    [JsonPropertyName("repositoryId")]
    public string? RepositoryId { get; init; }

    [JsonPropertyName("engine")]
    public string? Engine { get; init; }

    /// <summary>What to download: one entry per backed-up folder of the server (1-64).</summary>
    [JsonPropertyName("items")]
    public IReadOnlyList<LocalCopyItem> Items { get; init; } = [];

    /// <summary>Absolute local folder of this copy.</summary>
    [JsonPropertyName("targetFolder")]
    public string? TargetFolder { get; init; }

    /// <summary>"latest" (one copy, only changes downloaded) or "dated" (a new folder per download).</summary>
    [JsonPropertyName("mode")]
    public string Mode { get; init; } = LocalCopyModes.Latest;

    /// <summary>Dated mode: how many dated copies to keep (1-60); older ones are deleted.</summary>
    [JsonPropertyName("keepCount")]
    public int KeepCount { get; init; } = 7;

    /// <summary>Latest mode: remove local files that no longer exist in the backup.</summary>
    [JsonPropertyName("mirrorDeletes")]
    public bool MirrorDeletes { get; init; } = true;

    /// <summary>Optional download speed limit (bytes/second); null = no limit.</summary>
    [JsonPropertyName("maxDownloadBytesPerSecond")]
    public long? MaxDownloadBytesPerSecond { get; init; }

    /// <summary>Size of the backup (sum of the items), for the free-space check before starting.</summary>
    [JsonPropertyName("estimatedBytes")]
    public long? EstimatedBytes { get; init; }

    /// <summary>When the server backup was taken - names the dated folder.</summary>
    [JsonPropertyName("pointTime")]
    public DateTimeOffset? PointTime { get; init; }

    /// <summary>Shown in the marker file and the tray (e.g. "IN-NOI-VPS-002 - Tally plan").</summary>
    [JsonPropertyName("label")]
    public string? Label { get; init; }

    [JsonPropertyName("idempotencyKey")]
    public string? IdempotencyKey { get; init; }
}

public sealed class LocalCopyItem
{
    [JsonPropertyName("recoveryPointId")]
    public string? RecoveryPointId { get; init; }

    [JsonPropertyName("engineSnapshotId")]
    public string? EngineSnapshotId { get; init; }

    /// <summary>The server folder the snapshot was taken of. It is a SERVER path (often Windows), never used on this computer.</summary>
    [JsonPropertyName("sourceRoot")]
    public string? SourceRoot { get; init; }

    /// <summary>Folder name of this item inside the copy (e.g. "CloudDrive"); one plain name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Paths relative to <see cref="SourceRoot"/>; empty = the whole folder.</summary>
    [JsonPropertyName("selection")]
    public IReadOnlyList<string> Selection { get; init; } = [];
}

public static class LocalCopyModes
{
    public const string Latest = "latest";
    public const string Dated = "dated";
}

public static class RestoreTargetKinds
{
    public const string Original = "original";
    public const string Alternate = "alternate";
}

public static class RestoreModes
{
    public const string Overwrite = "overwrite";
    public const string Rename = "rename";
    public const string SkipExisting = "skip-existing";
}

/// <summary>§13 signed staged update. Cohort selection happens server-side; the agent verifies.</summary>
public sealed class AgentUpdateParameters
{
    [JsonPropertyName("updateId")]
    public string? UpdateId { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    /// <summary>HTTPS URL of the signed installer.</summary>
    [JsonPropertyName("packageUrl")]
    public string? PackageUrl { get; init; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; init; }

    [JsonPropertyName("sizeBytes")]
    public long? SizeBytes { get; init; }

    [JsonPropertyName("cohort")]
    public string? Cohort { get; init; }
}

/// <summary>Result payload returned in COMMAND_RESULT.output[0] for typed commands (JSON).</summary>
public sealed class TypedCommandAcceptance
{
    [JsonPropertyName("accepted")]
    public required bool Accepted { get; init; }

    [JsonPropertyName("jobId")]
    public string? JobId { get; init; }

    [JsonPropertyName("reasonCode")]
    public string? ReasonCode { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    /// <summary>Small synchronous result payload (e.g. a discovery.browse listing); null for job commands.</summary>
    [JsonPropertyName("data")]
    public object? Data { get; init; }
}

public sealed class DiscoveryBrowseParameters
{
    /// <summary>Absolute local folder to list; empty = list the allowed roots (or fixed drives).</summary>
    [JsonPropertyName("path")]
    public string? Path { get; init; }

    /// <summary>
    /// Folders the caller may browse inside (signed by the backend). Empty = any local fixed drive
    /// (dedicated / external devices). On shared servers this is the customer's own folder.
    /// </summary>
    [JsonPropertyName("allowedRoots")]
    public IReadOnlyList<string>? AllowedRoots { get; init; }

    [JsonPropertyName("maxEntries")]
    public int? MaxEntries { get; init; }
}

/// <summary>backup.quarantine.update - writes the marker file of one quarantine folder.</summary>
public sealed class QuarantineUpdateParameters
{
    /// <summary>Server id of the quarantine entry (written into the marker, sent back in events).</summary>
    [JsonPropertyName("itemId")]
    public string? ItemId { get; init; }

    /// <summary>Absolute path of the folder; must be a direct child of the agent's quarantine folder.</summary>
    [JsonPropertyName("folder")]
    public string? Folder { get; init; }

    /// <summary>When the agent deletes the folder; null with <see cref="KeepForever"/> = never by itself.</summary>
    [JsonPropertyName("expiresAt")]
    public DateTimeOffset? ExpiresAt { get; init; }

    [JsonPropertyName("keepForever")]
    public bool KeepForever { get; init; }
}

/// <summary>backup.quarantine.delete - deletes one quarantine folder now.</summary>
public sealed class QuarantineDeleteParameters
{
    [JsonPropertyName("itemId")]
    public string? ItemId { get; init; }

    [JsonPropertyName("folder")]
    public string? Folder { get; init; }
}
