using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.Transport;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Backup;

/// <summary>
/// HELLO capability profile (§3 "capability profiles"). "backup.v1" is only advertised when the
/// worker AND at least one engine are actually installed, so the backend never sends a backup
/// command this endpoint cannot execute.
/// </summary>
public sealed class AgentCapabilitiesProvider : IAgentCapabilitiesProvider
{
    public AgentCapabilitiesProvider(
        IOptions<BackupOptions> options,
        BackupPaths paths,
        IOptions<Sync.SyncOptions>? syncOptions = null,
        IOptions<Tally.TallyOptions>? tallyOptions = null,
        IOptions<Tally.TallyGatewayOptions>? tallyGatewayOptions = null)
    {
        var caps = new List<string>
        {
            AgentCapabilities.DurableEventsV1,
            AgentCapabilities.ActivationCodeV1,
            AgentCapabilities.SessionRenewV1,
            AgentCapabilities.WorkspaceUiV1,
            AgentCapabilities.WorkspaceFallbackV1,
            // fast parallel, resumable file transfer for Explorer uploads (FileTransfer/FileFetchHandler)
            Agent.Contracts.FileTransfer.FileTransferCapabilities.FetchV1
        };

        if (Directory.Exists(paths.UpdaterDirectory))
        {
            caps.Add(AgentCapabilities.SignedUpdateV1);
        }

        if (OperatingSystem.IsWindows())
        {
            caps.Add(AgentCapabilities.BackupAgentInstallV1);
        }

        if (BackupAgentPresence.IsInstalled())
        {
            caps.Add(AgentCapabilities.BackupDelegatedV1);
        }

        if (options.Value.Enabled || syncOptions?.Value.Enabled == true)
        {
            // discovery.browse: folder picker for backup AND for AikySpace sync ("Add folder"), see Program.cs.
            caps.Add(AgentCapabilities.DiscoveryV1);
        }

        EngineVersions = ReadEngineVersions(paths.EngineDirectory);
        if (options.Value.Enabled && File.Exists(paths.WorkerExecutable) && EngineVersions is { Count: > 0 })
        {
            caps.Add(AgentCapabilities.BackupV1);
            caps.Add(AgentCapabilities.RestoreV1);
        }

        if (syncOptions?.Value.Enabled == true)
        {
            // AikySpace one-way selective sync (sync.* typed commands + api/v1/sync control plane)
            caps.Add(Agent.Contracts.Sync.SyncCapabilities.SyncV1);
        }

        if (tallyGatewayOptions?.Value.Enabled == true)
        {
            // Integration Bridge: typed Tally HTTP (tally.http.post) instead of a PowerShell script per call.
            caps.Add(Agent.Contracts.Tally.TallyCapabilities.HttpPostV1);
            caps.Add(Agent.Contracts.Tally.TallyCapabilities.HttpPostGzipV1);
            if (tallyGatewayOptions.Value.InventoryEnabled)
            {
                caps.Add(Agent.Contracts.Tally.TallyCapabilities.InventoryV1);
            }
        }

        if (tallyOptions?.Value.Enabled == true && OperatingSystem.IsWindows())
        {
            // hosted "Connect Tally": tally.subscription.apply/remove run the connector inside this agent
            caps.Add(Agent.Contracts.Tally.TallyCapabilities.HostedV1);
        }

        Capabilities = caps;
    }

    public IReadOnlyList<string> Capabilities { get; }

    public IReadOnlyDictionary<string, string>? EngineVersions { get; }

    /// <summary>
    /// engines.manifest.json (shipped by the signed installer) - pins every engine binary by
    /// SHA-256 so the worker can fail closed on a tampered binary (§15).
    /// <code>{"engines":[{"name":"kopia","version":"0.21.1","file":"kopia.exe","sha256":"..."}]}</code>
    /// </summary>
    public static IReadOnlyDictionary<string, string>? ReadEngineVersions(string engineDirectory)
    {
        var manifest = Path.Combine(engineDirectory, "engines.manifest.json");
        if (!File.Exists(manifest))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var engine in doc.RootElement.GetProperty("engines").EnumerateArray())
            {
                var name = engine.GetProperty("name").GetString();
                var version = engine.TryGetProperty("version", out var v) ? v.GetString() : null;
                var file = engine.TryGetProperty("file", out var f) ? f.GetString() : null;
                if (name is BackupEngineNames.Kopia or BackupEngineNames.Restic or "rclone"
                    && version is not null && file is not null && File.Exists(Path.Combine(engineDirectory, file)))
                {
                    result[name] = version;
                }
            }

            return result.Keys.Any(k => k is BackupEngineNames.Kopia or BackupEngineNames.Restic) ? result : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
