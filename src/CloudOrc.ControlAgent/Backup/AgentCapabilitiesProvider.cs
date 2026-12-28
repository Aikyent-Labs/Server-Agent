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
        IOptions<Tally.TallyGatewayOptions>? tallyGatewayOptions = null,
        IOptions<ControlAgentOptions>? controlAgentOptions = null,
        Provisioning.ProvisioningOptions? provisioningOptions = null)
    {
        // CloudOrc Tally Agent on a customer PC: no server features are registered (Program.cs), so none are advertised.
        var tallyLocal = AgentProfiles.IsTallyLocal(controlAgentOptions?.Value.Profile);
        var caps = new List<string>
        {
            AgentCapabilities.DurableEventsV1,
            AgentCapabilities.ActivationCodeV1,
            AgentCapabilities.SessionRenewV1
        };
        if (tallyLocal)
        {
            caps.Add(AgentCapabilities.TallyLocalProfileV1);
        }
        else
        {
            caps.Add(AgentCapabilities.WorkspaceUiV1);
            caps.Add(AgentCapabilities.WorkspaceFallbackV1);
            // fast parallel, resumable file transfer for Explorer uploads (FileTransfer/FileFetchHandler)
            caps.Add(Agent.Contracts.FileTransfer.FileTransferCapabilities.FetchV1);
            if (OperatingSystem.IsWindows())
            {
                // Drive Guard (DriveGuard/DriveGuardService): backend sends drive.guard.refresh, skips its own hide script.
                caps.Add(Agent.Contracts.DriveGuard.DriveGuardCapabilities.GuardV1);

                // Provisioning Engine: registered (Program.cs) only when enabled, so its options singleton exists only then.
                // The backend sends provision.job.submit only to agents that advertise this; others keep the old path.
                if (provisioningOptions is { Enabled: true })
                {
                    caps.Add(Agent.Contracts.Provisioning.ProvisioningCapabilities.EngineV1);
                }
            }
        }

        if (Directory.Exists(paths.UpdaterDirectory))
        {
            caps.Add(AgentCapabilities.SignedUpdateV1);
        }

        if (OperatingSystem.IsWindows() && !tallyLocal)
        {
            caps.Add(AgentCapabilities.BackupAgentInstallV1);
        }

        if (BackupAgentPresence.IsInstalled() && !tallyLocal)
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
            caps.Add(Agent.Contracts.Sync.SyncCapabilities.EstimateV1);     // sync.estimate
            caps.Add(Agent.Contracts.Sync.SyncCapabilities.FileStatusV1);   // sync.status, sync.retry_files, checkpoint problems
        }

        if (tallyGatewayOptions?.Value.Enabled == true)
        {
            // Integration Bridge: typed Tally HTTP (tally.http.post) instead of a PowerShell script per call.
            caps.Add(Agent.Contracts.Tally.TallyCapabilities.HttpPostV1);
            caps.Add(Agent.Contracts.Tally.TallyCapabilities.HttpPostGzipV1);
            // Failure results carry error.phase / detail + queueWaitMs, bytes, port, inFlight, agentVersion, timings.
            caps.Add(Agent.Contracts.Tally.TallyCapabilities.HttpPostDiagV1);
            caps.Add(Agent.Contracts.Tally.TallyCapabilities.LogsTailV1);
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
