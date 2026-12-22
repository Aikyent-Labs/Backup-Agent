using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Sync;
using CloudOrc.Backup.Agent.Sync;
using CloudOrc.Backup.Agent.Transport;
using Microsoft.Extensions.Options;

namespace CloudOrc.Backup.Agent.Backup;

/// <summary>
/// HELLO capability profile of the AikySpace Sync PC agent: connection basics + sync only. No backup,
/// restore, database, quarantine or update capability is advertised, so the backend never
/// sends those commands here.
/// </summary>
public sealed class AgentCapabilitiesProvider : IAgentCapabilitiesProvider
{
    public AgentCapabilitiesProvider(IOptions<SyncOptions> sync)
    {
        var caps = new List<string>
        {
            AgentCapabilities.DurableEventsV1,
            AgentCapabilities.ActivationCodeV1,
            AgentCapabilities.SessionRenewV1,
            AgentCapabilities.InventoryV1
        };

        if (sync.Value.Enabled)
        {
            // discovery.browse = the "choose folder to sync" picker in AikySpace (lists folders, never reads files).
            caps.Add(AgentCapabilities.DiscoveryV1);
            caps.Add(SyncCapabilities.SyncV1);
            caps.Add(SyncCapabilities.EstimateV1);
            caps.Add(SyncCapabilities.FileStatusV1);
        }

        Capabilities = caps;
    }

    public IReadOnlyList<string> Capabilities { get; }

    public IReadOnlyDictionary<string, string>? EngineVersions => null;
}
