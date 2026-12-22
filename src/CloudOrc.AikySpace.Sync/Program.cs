using CloudOrc.Agent.Contracts.Identity;
using CloudOrc.Agent.Contracts.Versioning;
using CloudOrc.Backup.Agent.Backend;
using CloudOrc.Backup.Agent.Backup;
using CloudOrc.Backup.Agent.Cli;
using CloudOrc.Backup.Agent.Commands;
using CloudOrc.Backup.Agent.Configuration;
using CloudOrc.Backup.Agent.Discovery;
using CloudOrc.Backup.Agent.DurableQueue;
using CloudOrc.Backup.Agent.Enrollment;
using CloudOrc.Backup.Agent.Health;
using CloudOrc.Backup.Agent.Identity;
using CloudOrc.Backup.Agent.LocalStatus;
using CloudOrc.Backup.Agent.Platform;
using CloudOrc.Backup.Agent.ResourceGovernor;
using CloudOrc.Backup.Agent.Services;
using CloudOrc.Backup.Agent.Startup;
using CloudOrc.Backup.Agent.Sync;
using CloudOrc.Backup.Agent.Telemetry;
using CloudOrc.Backup.Agent.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Serilog;

// AikySpace Sync - the PC agent for AikyDoc / AikySpace folder sync (one binary: service + CLI).
//
//   aikyspace-sync                      run as the service (Windows Service / systemd / launchd)
//   aikyspace-sync activate CODE        connect this computer with a code from AikySpace / CloudOrc
//   aikyspace-sync status               connection + sync status (asks the running service)
//   aikyspace-sync diagnostics          support information (no secrets)
//   aikyspace-sync set-activation ...   where activation codes are redeemed (written by the installer)
//   aikyspace-sync restart-service      restart the service
//   aikyspace-sync --version
//
// Only the sync feature runs here: folders chosen in AikySpace are uploaded one way (PC -> AikySpace).
// It never deletes, moves or changes a file on this computer. No backup feature is started.
if (args.Length > 0 && CommandLine.IsCliCommand(args[0]))
{
    return await CommandLine.RunAsync(args).ConfigureAwait(false);
}

var builder = Host.CreateApplicationBuilder(args);
{
    var bootstrapOptions = builder.Configuration.GetSection(ControlAgentOptions.SectionName).Get<ControlAgentOptions>() ?? new ControlAgentOptions();
    builder.Configuration.AddJsonFile(ActivationSettingsFile.PathFor(bootstrapOptions.DataDirectory), optional: true, reloadOnChange: false);
}

builder.Services.Configure<ControlAgentOptions>(builder.Configuration.GetSection(ControlAgentOptions.SectionName));
builder.Services.Configure<AgentIdentityOptions>(builder.Configuration.GetSection(AgentIdentityOptions.SectionName));
builder.Services.Configure<BackupOptions>(builder.Configuration.GetSection(BackupOptions.SectionName));
builder.Services.Configure<ActivationOptions>(builder.Configuration.GetSection(ActivationOptions.SectionName));
builder.Services.Configure<SyncOptions>(builder.Configuration.GetSection(SyncOptions.SectionName));

var syncOptions = builder.Configuration.GetSection(SyncOptions.SectionName).Get<SyncOptions>() ?? new SyncOptions();
var agentOptions = builder.Configuration.GetSection(ControlAgentOptions.SectionName).Get<ControlAgentOptions>() ?? new ControlAgentOptions();
var backendOptions = builder.Configuration.GetSection(BackendConnectionOptions.SectionName).Get<BackendConnectionOptions>() ?? new BackendConnectionOptions();

DirectoryBootstrapper.EnsureDirectories(agentOptions);
DeviceKeyStore.DefaultKeyDirectory = Path.Combine(agentOptions.DataDirectory, "keys");

if (OperatingSystem.IsWindows() && agentOptions.HardenDataDirectoryAcl && !DataDirectoryAcl.IsHardened(agentOptions.DataDirectory))
{
    var dataDirectory = agentOptions.DataDirectory;
    _ = Task.Run(() =>
    {
        if (OperatingSystem.IsWindows() && DataDirectoryAcl.Harden(dataDirectory) is { } aclError)
        {
            Console.Error.WriteLine($"WARNING: could not restrict {dataDirectory} to SYSTEM and Administrators: {aclError}");
        }
    });
}

// Once activated, the backend-issued URL always wins over appsettings.json.
var enrolledState = new EnrolledStateStore(Options.Create(agentOptions), NullLogger<EnrolledStateStore>.Instance).TryLoad();
var activated = enrolledState is not null;
if (enrolledState is not null)
{
    backendOptions.Enabled = true;
    backendOptions.Url = enrolledState.BackendUrl;
}

builder.Logging.ClearProviders();
builder.Services.AddSerilog((services, loggerConfiguration) => loggerConfiguration
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(agentOptions.LogsDirectory, "aikyspace-sync-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        fileSizeLimitBytes: 20 * 1024 * 1024,
        rollOnFileSizeLimit: true,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"));

if (backendOptions.Enabled)
{
    var isInsecureWs = backendOptions.Url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase);
    if (isInsecureWs && !backendOptions.DevelopmentAllowInsecureWs && !activated)
    {
        throw new InvalidOperationException(
            $"BackendConnection.Url ('{backendOptions.Url}') uses insecure ws:// but DevelopmentAllowInsecureWs is false. Refusing to start.");
    }

    if (string.IsNullOrWhiteSpace(backendOptions.Url))
    {
        throw new InvalidOperationException("BackendConnection.Enabled is true but BackendConnection.Url is empty.");
    }
}

builder.Services.AddWindowsService(options => options.ServiceName = AgentPlatform.WindowsServiceName);
builder.Services.AddSystemd();

builder.Services.AddSingleton<IOptions<BackendConnectionOptions>>(Options.Create(backendOptions));
builder.Services.AddSingleton<EnrolledStateStore>();
builder.Services.AddSingleton<ControlAgentHealthState>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<BackupPaths>();
builder.Services.AddSingleton<BackendLinkState>();

// ---- Durable local state (command inbox + outbox). The backup tables exist but stay empty.
builder.Services.AddSingleton(sp => new AgentStateDatabase(
    sp.GetRequiredService<BackupPaths>().StateDatabase,
    sp.GetRequiredService<ILogger<AgentStateDatabase>>()));
builder.Services.AddSingleton(sp => new CommandInboxStore(sp.GetRequiredService<AgentStateDatabase>()));
builder.Services.AddSingleton(sp => new OutboxStore(sp.GetRequiredService<AgentStateDatabase>()));
builder.Services.AddSingleton(sp => new BackupPolicyStore(sp.GetRequiredService<AgentStateDatabase>()));
builder.Services.AddSingleton(sp => new BackupJobStore(sp.GetRequiredService<AgentStateDatabase>()));
builder.Services.AddHostedService<DurableStateRetentionService>();

// ---- Own budget: a PC agent must stay small (trim when idle, flag breaches).
builder.Services.AddSingleton<CoreBudgetMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CoreBudgetMonitor>());

// ---- Sync engine: own SQLite file next to the agent state; works offline and resumes after restarts.
if (syncOptions.Enabled)
{
    builder.Services.AddSingleton(sp => new SyncDatabase(
        Path.Combine(Path.GetDirectoryName(sp.GetRequiredService<BackupPaths>().StateDatabase)!, "sync.db"),
        sp.GetRequiredService<ILogger<SyncDatabase>>()));
    builder.Services.AddSingleton<SyncStore>();
    builder.Services.AddSingleton<ILocalStatusSummaryProvider>(sp =>
        sp.GetService<SyncCoordinator>() is { } coordinator
            ? new SyncLocalSummary(sp.GetRequiredService<SyncStore>(), coordinator)
            : new NotActivatedSummary());
}

// ---- Local status IPC (`aikyspace-sync status`, installer activation): works activated or not.
builder.Services.AddSingleton<ActivationService>();
builder.Services.AddHostedService<AgentStatusPipeServer>();

if (backendOptions.Enabled)
{
    builder.Services.AddSingleton<AgentIdentityProvider>();
    builder.Services.AddSingleton(sp => sp.GetRequiredService<AgentIdentityProvider>().GetIdentity());
    builder.Services.AddSingleton<OutgoingMessageChannel>();
    builder.Services.AddSingleton<TelemetryCollector>();

    // ---- Transport: renewable credential, HTTPS control plane, device key, capability profile.
    builder.Services.AddSingleton<AgentCredentialProvider>();
    builder.Services.AddSingleton<BackendApiClient>();
    builder.Services.AddSingleton(_ => new DeviceKeyStore());
    builder.Services.AddSingleton<SessionRenewalService>();
    builder.Services.AddSingleton<ISessionRenewer>(sp => sp.GetRequiredService<SessionRenewalService>());
    builder.Services.AddSingleton<IAgentCapabilitiesProvider, AgentCapabilitiesProvider>();
    builder.Services.AddHostedService<CredentialRenewalScheduler>();
    builder.Services.AddSingleton<CertificateRotationService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<CertificateRotationService>());
    builder.Services.AddSingleton<ITypedCommandHandler, CertificateRenewHandler>();

    builder.Services.AddSingleton<OutboxDispatcherService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxDispatcherService>());

    // ---- Typed commands: allow-listed, versioned, signed, idempotent via the durable inbox.
    builder.Services.AddSingleton(sp => new CommandSignatureVerifier(
        sp.GetRequiredService<EnrolledStateStore>().TryLoad()?.CommandSigningPublicKey,
        agentOptions.RequireSignedTypedCommands,
        sp.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton(sp => new TypedCommandDispatcher(
        sp.GetServices<ITypedCommandHandler>(),
        sp.GetRequiredService<CommandInboxStore>(),
        sp.GetRequiredService<OutgoingMessageChannel>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<TypedCommandDispatcher>>(),
        sp.GetRequiredService<CommandSignatureVerifier>()));
    builder.Services.AddSingleton<ITypedCommandRouter>(sp => sp.GetRequiredService<TypedCommandDispatcher>());
    builder.Services.AddSingleton<ITypedCommandHandler, CredentialRenewHandler>();

    // ---- Machine inventory (name, OS, disks) so AikySpace can show which computer this is.
    builder.Services.AddSingleton<MachineInventoryCollector>();
    builder.Services.AddSingleton<ITypedCommandHandler, InventoryRefreshHandler>();
    builder.Services.AddSingleton<InventoryPublisherService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<InventoryPublisherService>());

    if (syncOptions.Enabled)
    {
        // ---- AikySpace one-way sync + AikyDoc estimate / per-file status / retry. Same engine as the
        // CloudOrc Server Agent; here PauseOnBattery is on and the budgets are lower (appsettings.json).
        builder.Services.AddSingleton<SyncTransport>();
        builder.Services.AddSingleton<SyncCoordinator>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncCoordinator>());
        builder.Services.AddSingleton<ITypedCommandHandler, DiscoveryBrowseHandler>();   // folder picker
        builder.Services.AddSingleton<ITypedCommandHandler, SyncPolicyApplyHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncPolicyRemoveHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncPauseHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncResumeHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncRescanHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncRevokeHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncEstimateHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncStatusHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncRetryFilesHandler>();
    }

    builder.Services.AddHostedService(sp => new BackendConnectionService(
        sp.GetRequiredService<IOptions<BackendConnectionOptions>>(),
        sp.GetRequiredService<AgentIdentity>(),
        sp.GetRequiredService<OutgoingMessageChannel>(),
        sp.GetRequiredService<ControlAgentHealthState>(),
        sp.GetRequiredService<ILogger<BackendConnectionService>>(),
        sp.GetRequiredService<AgentCredentialProvider>(),
        sp.GetRequiredService<ITypedCommandRouter>(),
        sp.GetRequiredService<IAgentCapabilitiesProvider>(),
        sp.GetRequiredService<ISessionRenewer>(),
        sp.GetRequiredService<BackendLinkState>(),
        sp.GetRequiredService<IOptions<ControlAgentOptions>>(),
        sp.GetRequiredService<EnrolledStateStore>()));
    builder.Services.AddHostedService<HeartbeatPublisherService>();
    builder.Services.AddHostedService<TelemetryPublisherService>();
}

builder.Services.AddHostedService<CoreLivenessService>();
builder.Services.AddHostedService<HealthPipeServer>();

var host = builder.Build();

try
{
    Log.Information(
        "AikySpace Sync {Version} starting on {Os} ({Arch}). Data directory: {DataDirectory}. Activated={Activated}.",
        AgentVersionInfo.GetVersion(), AgentIdentityInfo.OsDescription, AgentIdentityInfo.Architecture,
        agentOptions.DataDirectory, activated);
    if (!activated)
    {
        Log.Information("This computer is not connected yet. Run: aikyspace-sync activate <CODE> (code from AikySpace / CloudOrc).");
    }

    host.Run();
}
finally
{
    Log.CloseAndFlush();
}

return 0;

/// <summary>Before activation there is no sync engine yet.</summary>
internal sealed class NotActivatedSummary : ILocalStatusSummaryProvider
{
    public string? Summary() => "Not connected yet";
}
