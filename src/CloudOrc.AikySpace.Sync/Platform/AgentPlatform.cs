namespace CloudOrc.Backup.Agent.Platform;

/// <summary>
/// Where and how the AikySpace Sync PC agent lives. Every name differs from the Backup Agent's, so both
/// can be installed on the same computer.
/// <code>
///             install root                        data root                          service
/// Windows     C:\Program Files\AikySpace\Sync     C:\ProgramData\AikySpace\Sync      AikySpaceSync (Windows Service)
/// Linux       /opt/aikyspace-sync                 /var/lib/aikyspace-sync            aikyspace-sync.service (systemd)
/// macOS       /Library/AikySpace/Sync             /Library/Application Support/AikySpaceSync  com.aikyspace.sync (launchd)
/// </code>
/// </summary>
public static class AgentPlatform
{
    public const string WindowsServiceName = "AikySpaceSync";

    /// <summary>This agent has no watchdog service; the names point at nothing and query as "not installed".</summary>
    public const string WindowsWatchdogServiceName = "AikySpaceSyncWatchdog";
    public const string SystemdUnit = "aikyspace-sync.service";
    public const string SystemdWatchdogUnit = "aikyspace-sync-watchdog.service";
    public const string LaunchdLabel = "com.aikyspace.sync";
    public const string LaunchdWatchdogLabel = "com.aikyspace.sync.watchdog";

    /// <summary>Local IPC names (named pipe on Windows, Unix domain socket elsewhere).</summary>
    public const string HealthPipeName = "AikySpace.Sync.Agent.Health";
    public const string StatusPipeName = "AikySpace.Sync.Agent.Status";

    public static string OsName =>
        OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "unknown";

    public static string ExeSuffix => OperatingSystem.IsWindows() ? ".exe" : "";

    public static string DefaultDataDirectory =>
        OperatingSystem.IsWindows() ? @"C:\ProgramData\AikySpace\Sync"
        : OperatingSystem.IsMacOS() ? "/Library/Application Support/AikySpaceSync"
        : "/var/lib/aikyspace-sync";

    public static string DefaultInstallRoot =>
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AikySpace", "Sync")
        : OperatingSystem.IsMacOS() ? "/Library/AikySpace/Sync"
        : "/opt/aikyspace-sync";

    public static string InstallRootFromBaseDirectory(string baseDirectory) =>
        Path.GetFullPath(Path.Combine(baseDirectory, ".."));

    public static string ServiceDisplayName => OperatingSystem.IsWindows() ? WindowsServiceName
        : OperatingSystem.IsMacOS() ? LaunchdLabel
        : SystemdUnit;

    /// <summary>True when running with full machine rights (root / LocalSystem / Administrator).</summary>
    public static bool IsElevated()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)
                   || identity.IsSystem;
        }

        return Environment.UserName == "root" || NativeUnix.GetEffectiveUserId() == 0;
    }
}
