using System.Runtime.Versioning;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.DurableQueue;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace CloudOrc.ControlAgent.Provisioning;

/// <summary>
/// Named locks a step holds while it runs (AppControl.ini, firewall, installer...). Non-blocking: the engine
/// tries all of a step's locks at once and simply starts the step later when one is busy, so a waiting step
/// never blocks a slot.
/// </summary>
public sealed class ResourceLocks
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, string> _holders = new(StringComparer.OrdinalIgnoreCase);

    public bool TryAcquireAll(IReadOnlyCollection<string> names, string holder)
    {
        if (names.Count == 0)
        {
            return true;
        }

        lock (_sync)
        {
            if (names.Any(n => _holders.ContainsKey(n)))
            {
                return false;
            }

            foreach (var name in names)
            {
                _holders[name] = holder;
            }

            return true;
        }
    }

    public void ReleaseAll(IReadOnlyCollection<string> names, string holder)
    {
        lock (_sync)
        {
            foreach (var name in names)
            {
                if (_holders.TryGetValue(name, out var current) && current == holder)
                {
                    _holders.Remove(name);
                }
            }
        }
    }

    public IReadOnlyDictionary<string, string> Snapshot()
    {
        lock (_sync)
        {
            return new Dictionary<string, string>(_holders, StringComparer.OrdinalIgnoreCase);
        }
    }
}

/// <summary>Server load as seen by the engine (Watchdog snapshot + a direct Windows Installer check).</summary>
public interface IServerPressure
{
    /// <summary>Fresh Watchdog snapshot, or null when the Watchdog is missing / old.</summary>
    ServerSnapshot? Current();

    /// <summary>true while another Windows Installer (msiexec) install is running.</summary>
    bool InstallerBusy();

    JsonElement? RawSnapshot();

    JsonElement? RawRecoveries();
}

public sealed class WatchdogServerPressure(ProvisioningOptions options, TimeProvider time, ILogger<WatchdogServerPressure> logger) : IServerPressure
{
    private DateTimeOffset _readAt;
    private ServerSnapshot? _cached;
    private JsonElement? _raw;
    private bool _warned;

    public ServerSnapshot? Current()
    {
        Refresh();
        return _cached is not null && time.GetUtcNow() - _cached.MeasuredAt <= TimeSpan.FromSeconds(options.SnapshotMaxAgeSeconds) ? _cached : null;
    }

    public JsonElement? RawSnapshot() => Current() is null ? null : _raw;

    public JsonElement? RawRecoveries()
    {
        try
        {
            if (!File.Exists(options.WatchdogRecoveryHistoryPath))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(options.WatchdogRecoveryHistoryPath));
            return doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public bool InstallerBusy()
    {
        if (Current() is { InstallerBusy: true })
        {
            return true;
        }

        // Windows Installer holds this mutex while an install runs (on every Windows version).
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (Mutex.TryOpenExisting(@"Global\_MSIExecute", out var mutex))
                {
                    mutex.Dispose();
                    return true;
                }
            }
            catch (UnauthorizedAccessException)
            {
                return true; // exists but not ours to open: an install is running
            }
        }

        return false;
    }

    private void Refresh()
    {
        var now = time.GetUtcNow();
        if (now - _readAt < TimeSpan.FromSeconds(5))
        {
            return;
        }

        _readAt = now;
        try
        {
            if (!File.Exists(options.WatchdogSnapshotPath))
            {
                _cached = null;
                _raw = null;
                return;
            }

            var json = File.ReadAllText(options.WatchdogSnapshotPath);
            _cached = JsonSerializer.Deserialize<ServerSnapshot>(json, ProvisioningProtocol.JsonOptions);
            using var doc = JsonDocument.Parse(json);
            _raw = doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (!_warned)
            {
                _warned = true;
                logger.LogWarning(ex, "Could not read the Watchdog server snapshot {Path}; slots are not load-adapted.", options.WatchdogSnapshotPath);
            }
        }
    }
}

/// <summary>Which Windows Server this is. Steps are written to need no per-version branches; this is for reports.</summary>
public static class OsProfile
{
    public static (int? Build, string? Name) Detect()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (null, null);
        }

        return DetectWindows();
    }

    public static string FriendlyName(int build) => build switch
    {
        >= 26100 => "Windows Server 2025",
        >= 20348 => "Windows Server 2022",
        >= 17763 => "Windows Server 2019",
        >= 14393 => "Windows Server 2016",
        >= 9600 => "Windows Server 2012 R2",
        >= 9200 => "Windows Server 2012",
        _ => $"Windows build {build}"
    };

    [SupportedOSPlatform("windows")]
    private static (int? Build, string? Name) DetectWindows()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var buildText = key?.GetValue("CurrentBuildNumber") as string;
            var product = key?.GetValue("ProductName") as string;
            if (int.TryParse(buildText, out var build))
            {
                // ProductName still says "Windows 10" on some client builds; for servers it is accurate.
                return (build, product ?? FriendlyName(build));
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // fall through
        }

        return (Environment.OSVersion.Version.Build, FriendlyName(Environment.OSVersion.Version.Build));
    }
}

/// <summary>Where job events go.</summary>
public interface IProvisioningEventSink
{
    void Publish(ProvisioningJobEvent jobEvent);
}

/// <summary>
/// Durable outbox (agent-state.db) -> HTTPS control plane, the same path backup events use: an agent restart
/// or a network outage never loses a step result; the backend de-duplicates on eventId. Heartbeats are
/// "progress" rows (may be dropped by the outbox size cap), everything else is kept.
/// </summary>
public sealed class OutboxProvisioningEventSink(OutboxStore outbox, OutboxDispatcherService dispatcher, TimeProvider time) : IProvisioningEventSink
{
    public void Publish(ProvisioningJobEvent jobEvent)
    {
        var heartbeat = jobEvent.Type == ProvisioningEventTypes.JobHeartbeat;
        outbox.Enqueue(new OutboxItem
        {
            EventId = jobEvent.EventId,
            Kind = heartbeat ? OutboxKinds.JobProgress : OutboxKinds.JobEvent,
            Route = ProvisioningProtocol.EventsRoute(jobEvent.JobId),
            Payload = JsonSerializer.Serialize(jobEvent, ProvisioningProtocol.JsonOptions),
            JobId = jobEvent.JobId,
            IsTerminal = ProvisioningEventTypes.IsTerminal(jobEvent.Type)
        }, time.GetUtcNow());
        dispatcher.Wake();
    }
}

/// <summary>Writes the engine heartbeat file the Watchdog checks (atomic replace).</summary>
public sealed class EngineHeartbeatFile(string path, ILogger logger)
{
    private bool _warned;

    public string FilePath => path;

    public void Write(ProvisioningEngineHeartbeat heartbeat)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(heartbeat, ProvisioningProtocol.JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_warned)
            {
                _warned = true;
                logger.LogWarning(ex, "Could not write the provisioning heartbeat file {Path}.", path);
            }
        }
    }
}
