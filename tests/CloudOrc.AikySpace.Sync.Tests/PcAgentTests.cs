using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Sync;
using CloudOrc.Backup.Agent.Backup;
using CloudOrc.Backup.Agent.Platform;
using CloudOrc.Backup.Agent.Sync;
using Microsoft.Extensions.Options;

namespace CloudOrc.AikySpace.Sync.Tests;

/// <summary>The PC exe: own identity, sync-only capabilities, battery pause and its status line.</summary>
public class PcAgentTests
{
    [Fact]
    public void Identity_and_names_differ_from_the_backup_agent()
    {
        Assert.Equal("aikyspace-sync", AgentIdentityInfo.AgentKind);
        Assert.Equal("AikySpaceSync", AgentPlatform.WindowsServiceName);
        Assert.NotEqual("CloudOrc.Backup.Agent.Status", AgentPlatform.StatusPipeName);
        Assert.NotEqual(LocalStatusProtocol.PipeName, AgentPlatform.StatusPipeName);
        Assert.DoesNotContain("CloudOrc\\Backup", AgentPlatform.DefaultDataDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Advertises_sync_only_never_backup()
    {
        var caps = new AgentCapabilitiesProvider(Options.Create(new SyncOptions { Enabled = true })).Capabilities;
        Assert.Contains(SyncCapabilities.SyncV1, caps);
        Assert.Contains(SyncCapabilities.EstimateV1, caps);
        Assert.Contains(SyncCapabilities.FileStatusV1, caps);
        Assert.Contains(AgentCapabilities.DiscoveryV1, caps);
        foreach (var backup in new[]
                 {
                     AgentCapabilities.BackupV1, AgentCapabilities.RestoreV1, AgentCapabilities.LocalCopyV1,
                     AgentCapabilities.StandaloneBackupAgent, AgentCapabilities.SignedUpdateV1,
                     AgentCapabilities.DatabaseDiscoverV1, AgentCapabilities.BackupQuarantineV1
                 })
        {
            Assert.DoesNotContain(backup, caps);
        }
    }

    [Fact]
    public void Sync_disabled_advertises_no_sync()
    {
        var caps = new AgentCapabilitiesProvider(Options.Create(new SyncOptions { Enabled = false })).Capabilities;
        Assert.DoesNotContain(SyncCapabilities.SyncV1, caps);
        Assert.DoesNotContain(AgentCapabilities.DiscoveryV1, caps);
    }

    [Fact]
    public void Pc_settings_pause_on_battery_and_use_lower_budgets()
    {
        var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
        var sync = json.RootElement.GetProperty("Sync");
        Assert.True(sync.GetProperty("PauseOnBattery").GetBoolean());
        Assert.True(sync.GetProperty("HashReadMbPerSecond").GetDouble() <= 20);
        Assert.False(json.RootElement.GetProperty("Backup").GetProperty("Enabled").GetBoolean());
        Assert.False(new SyncOptions().PauseOnBattery); // server default stays off
    }

    [Fact]
    public void Power_override_is_respected()
    {
        try
        {
            SyncPower.Override = () => true;
            Assert.True(SyncPower.OnBattery());
            SyncPower.Override = () => false;
            Assert.False(SyncPower.OnBattery());
        }
        finally
        {
            SyncPower.Override = null;
        }
    }

    private static SyncRootRecord Root(string id, string state = SyncStates.Idle) =>
        new(id, "c1", @"D:\Docs\" + id, 1, state, null, null, null, false);

    [Fact]
    public void Summary_lines()
    {
        Assert.StartsWith("No folder chosen", SyncLocalSummary.Describe([], new Dictionary<string, string>(), _ => 0));
        Assert.Equal("Up to date (1 folder)", SyncLocalSummary.Describe([Root("a")], new Dictionary<string, string>(), _ => 0));
        Assert.Equal("Uploading (2 folders) - 3 file(s) need attention",
            SyncLocalSummary.Describe([Root("a"), Root("b")], new Dictionary<string, string> { ["b"] = SyncStates.Uploading }, id => id == "a" ? 3 : 0));
        Assert.StartsWith("Paused - on battery",
            SyncLocalSummary.Describe([Root("a")], new Dictionary<string, string> { ["a"] = SyncStates.PausedBattery }, _ => 0));
        Assert.StartsWith("Sync stopped by AikySpace",
            SyncLocalSummary.Describe([Root("a", SyncStates.Revoked)], new Dictionary<string, string>(), _ => 0));
    }
}
