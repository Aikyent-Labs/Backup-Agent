using System.Runtime.InteropServices;

namespace CloudOrc.Backup.Agent.Platform;

/// <summary>What this agent tells the backend about itself (HELLO + activation).</summary>
public static class AgentIdentityInfo
{
    /// <summary>
    /// The AikySpace Sync PC agent. The backend must route only sync.* commands to it (CloudOrc Phase 5);
    /// anything else is answered CAPABILITY_NOT_AVAILABLE by the dispatcher.
    /// </summary>
    public const string AgentKind = "aikyspace-sync";

    public static string Architecture => RuntimeInformation.OSArchitecture switch
    {
        System.Runtime.InteropServices.Architecture.X64 => "x64",
        System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
        System.Runtime.InteropServices.Architecture.X86 => "x86",
        var other => other.ToString().ToLowerInvariant()
    };

    public static string OsDescription => RuntimeInformation.OSDescription.Trim();
}
