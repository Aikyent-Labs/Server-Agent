using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Health;
using CloudOrc.Agent.Contracts.Identity;
using CloudOrc.Agent.Contracts.Protocol;
using CloudOrc.Agent.Contracts.Tally;
using CloudOrc.ControlAgent.Backend;
using CloudOrc.ControlAgent.Health;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>
/// Tally Inventory + Change Watcher (plan Phase 2). Every <see cref="TallyGatewayOptions.InventoryIntervalSeconds"/> it
/// asks every running Tally on this server (discovered listen ports + configured ports) which companies are
/// loaded and their AlterID high-water marks (AltMstId / AltVchId) - one tiny local HTTP call per instance - and
/// pushes a TALLY_INVENTORY message to the backend:
/// <list type="bullet">
/// <item>STARTUP after every (re)connect (the backend's in-memory view starts from scratch),</item>
/// <item>CHANGE as soon as anything differs (a company was opened/closed, a voucher or master was saved),</item>
/// <item>HEARTBEAT every <see cref="TallyGatewayOptions.InventoryHeartbeatSeconds"/> while unchanged.</item>
/// </list>
/// The backend then pulls a company only when its data actually changed, instead of polling every company on a
/// schedule. This scan never competes with real work: it does not queue for a busy Tally port (that instance is
/// reported "stale" with its last known values) and it skips a round while the machine CPU is above the soft limit.
/// </summary>
public sealed class TallyInventoryService : BackgroundService
{
    private const int MaxInstances = 32;
    private const int MaxResponseBytes = 512 * 1024;

    private readonly TallyPortAllowlist _ports;
    private readonly TallyHttpGateway _gateway;
    private readonly TallyGatewayOptions _options;
    private readonly AgentIdentity _identity;
    private readonly OutgoingMessageChannel _outgoing;
    private readonly Func<bool> _isConnected;
    private readonly Func<int, int?> _sessionOf;
    private readonly Func<int, string?> _versionOf;
    private readonly Dictionary<int, string?> _versionCache = [];
    private readonly TimeProvider _time;
    private readonly ILogger<TallyInventoryService> _logger;

    private Dictionary<int, TallyInventoryInstance> _last = [];
    private string? _lastSentFingerprint;
    private DateTimeOffset _lastSentAt = DateTimeOffset.MinValue;
    private bool _needResync = true;
    private bool _scannedOnce;
    private long _seq;

    public TallyInventoryService(
        TallyPortAllowlist ports,
        TallyHttpGateway gateway,
        IOptions<TallyGatewayOptions> options,
        AgentIdentity identity,
        OutgoingMessageChannel outgoing,
        Func<bool> isConnected,
        TimeProvider time,
        ILogger<TallyInventoryService> logger,
        Func<int, int?>? sessionOf = null,
        Func<int, string?>? versionOf = null)
    {
        _versionOf = versionOf ?? VersionOfProcess;
        _ports = ports;
        _gateway = gateway;
        _options = options.Value;
        _identity = identity;
        _outgoing = outgoing;
        _isConnected = isConnected;
        _sessionOf = sessionOf ?? SessionOfProcess;
        _time = time;
        _logger = logger;
        _seq = time.GetUtcNow().ToUnixTimeMilliseconds();
    }

    /// <summary>DI: connected = the backend WebSocket is up right now.</summary>
    public static TallyInventoryService Create(IServiceProvider sp, ControlAgentHealthState health) => new(
        sp.GetRequiredService<TallyPortAllowlist>(),
        sp.GetRequiredService<TallyHttpGateway>(),
        sp.GetRequiredService<IOptions<TallyGatewayOptions>>(),
        sp.GetRequiredService<AgentIdentity>(),
        sp.GetRequiredService<OutgoingMessageChannel>(),
        () => health.Snapshot(TimeSpan.FromSeconds(30)).BackendConnectionState == BackendConnectionState.Connected,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<TallyInventoryService>>());

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(_options.InventoryIntervalSeconds, 10, 600));
        _logger.LogInformation("Tally inventory watcher starting (every {Seconds}s).", interval.TotalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Never let the watcher die: one bad round is just skipped.
                _logger.LogDebug(ex, "Tally inventory round failed.");
            }

            try
            {
                await Task.Delay(interval, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>One round: scan (when useful) and send when needed. Returns the message sent, else null.</summary>
    public async Task<TallyInventoryMessage?> RunOnceAsync(CancellationToken cancellationToken)
    {
        if (!_isConnected())
        {
            // The backend forgets the inventory with the session; resend a full one after reconnect.
            _needResync = true;
            return null;
        }

        // Governor: when the machine is hot, the people using Tally win. Keep the last view (heartbeat still goes).
        if (!_scannedOnce || !_gateway.UnderPressure)
        {
            _last = await ScanAsync(cancellationToken).ConfigureAwait(false);
            _scannedOnce = true;
        }

        var instances = _last.Values.OrderBy(i => i.Port).ToList();
        var fingerprint = Fingerprint(instances);
        var now = _time.GetUtcNow();
        string? reason = null;
        if (_needResync)
        {
            reason = TallyInventoryReasons.Startup;
        }
        else if (!string.Equals(fingerprint, _lastSentFingerprint, StringComparison.Ordinal))
        {
            reason = TallyInventoryReasons.Change;
        }
        else if (now - _lastSentAt >= TimeSpan.FromSeconds(Math.Clamp(_options.InventoryHeartbeatSeconds, 60, 3600)))
        {
            reason = TallyInventoryReasons.Heartbeat;
        }

        if (reason is null)
        {
            return null;
        }

        var message = new TallyInventoryMessage
        {
            AgentId = _identity.AgentId,
            ServerId = _identity.ServerId,
            Timestamp = now,
            Seq = Interlocked.Increment(ref _seq),
            Reason = reason,
            Instances = instances
        };
        if (!_outgoing.TryEnqueue(JsonSerializer.Serialize(message, ProtocolJson.Options)))
        {
            return null;
        }

        _needResync = false;
        _lastSentFingerprint = fingerprint;
        _lastSentAt = now;
        if (reason == TallyInventoryReasons.Change)
        {
            _logger.LogInformation("Tally inventory changed: {Instances} instance(s), {Companies} company(ies).",
                instances.Count, instances.Sum(i => i.Companies.Count));
        }

        return message;
    }

    private async Task<Dictionary<int, TallyInventoryInstance>> ScanAsync(CancellationToken cancellationToken)
    {
        var discovered = _ports.Discovered(forceRefresh: false);
        var ports = discovered.Keys.Concat(_ports.ConfiguredPorts).Distinct().OrderBy(p => p).Take(MaxInstances).ToList();
        var timeout = Math.Clamp(_options.InventoryTimeoutSeconds, 5, 60);
        var tasks = ports.Select(async port =>
        {
            discovered.TryGetValue(port, out var owner);
            var request = new ValidatedTallyRequest(port, TallyCompanyListParser.RequestBytes, timeout, MaxResponseBytes,
                TallyContentTypes.Xml, [], string.Empty, 0);
            var result = await _gateway.PostAsync(request, cancellationToken, waitForSlot: false, new TallyCallInfo(CommandType: "inventory")).ConfigureAwait(false);
            return BuildInstance(port, owner, result);
        });
        var instances = await Task.WhenAll(tasks).ConfigureAwait(false);
        return instances.ToDictionary(i => i.Port);
    }

    private TallyInventoryInstance BuildInstance(int port, ListeningPort owner, TallyHttpPostResult result)
    {
        var pid = owner.Port == port ? owner.ProcessId : 0;
        var processName = owner.Port == port ? owner.ProcessName : null;
        var sessionId = pid > 0 ? _sessionOf(pid) : null;
        var version = pid > 0 ? Version(pid) : null;

        if (result.Error?.Code == TallyErrorCodes.Busy)
        {
            // Busy serving a real request: report the last known companies, marked stale (not a change).
            if (_last.TryGetValue(port, out var previous))
            {
                return new TallyInventoryInstance
                {
                    Port = port, ProcessId = pid, SessionId = sessionId, ProcessName = processName, ProductVersion = version,
                    Reachable = previous.Reachable, AnswersXml = previous.AnswersXml, Stale = true, LatencyMs = previous.LatencyMs, Error = previous.Error,
                    Capped = previous.Capped, Companies = previous.Companies
                };
            }

            return new TallyInventoryInstance
            {
                Port = port, ProcessId = pid, SessionId = sessionId, ProcessName = processName, ProductVersion = version, Reachable = true, Stale = true
            };
        }

        if (!result.Ok || result.BodyBase64 is null)
        {
            _gateway.Directory.Update(port, new TallyPortKnowledge(_time.GetUtcNow(), false, null, false));
            return new TallyInventoryInstance
            {
                Port = port, ProcessId = pid, SessionId = sessionId, ProcessName = processName, ProductVersion = version,
                Reachable = false, AnswersXml = false, LatencyMs = result.LatencyMs, Error = Truncate(result.Error?.Message ?? result.Error?.Code)
            };
        }

        var text = TallyCompanyListParser.Decode(Convert.FromBase64String(result.BodyBase64));
        var parsed = TallyCompanyListParser.Parse(text);
        var answersXml = text.Contains("<ENVELOPE", StringComparison.OrdinalIgnoreCase);
        _gateway.Directory.Update(port, new TallyPortKnowledge(_time.GetUtcNow(), true,
            parsed.Companies.Select(c => c.Name).ToList(), parsed.Error is null && !parsed.Capped && !result.Truncated && answersXml));
        return new TallyInventoryInstance
        {
            Port = port, ProcessId = pid, SessionId = sessionId, ProcessName = processName, ProductVersion = version,
            Reachable = true, AnswersXml = answersXml, LatencyMs = result.LatencyMs, Error = Truncate(parsed.Error),
            Capped = parsed.Capped || result.Truncated, Companies = parsed.Companies
        };
    }

    /// <summary>What counts as a change: who listens where, reachability, and each company's identity + AlterIDs.</summary>
    public static string Fingerprint(IEnumerable<TallyInventoryInstance> instances)
    {
        var sb = new StringBuilder();
        foreach (var i in instances.OrderBy(i => i.Port))
        {
            sb.Append(i.Port).Append('|').Append(i.ProcessId).Append('|').Append(i.Reachable ? '1' : '0').Append('|')
                .Append(i.Capped ? '1' : '0').Append('\n');
            foreach (var c in i.Companies.OrderBy(c => c.Guid ?? c.Name, StringComparer.Ordinal))
            {
                sb.Append("  ").Append(c.Guid).Append('|').Append(c.Name).Append('|').Append(c.AltMstId).Append('|')
                    .Append(c.AltVchId).Append('\n');
            }
        }

        return sb.ToString();
    }

    private static string? Truncate(string? s) => s is null ? null : s.Length <= 300 ? s : s[..300];

    private string? Version(int pid)
    {
        if (!_versionCache.TryGetValue(pid, out var v))
        {
            v = _versionOf(pid);
            if (_versionCache.Count > 64)
            {
                _versionCache.Clear();
            }

            _versionCache[pid] = v;
        }

        return v;
    }

    private static string? VersionOfProcess(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            var info = p.MainModule?.FileVersionInfo;
            var v = info?.ProductVersion ?? info?.FileVersion;
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static int? SessionOfProcess(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.SessionId;
        }
        catch
        {
            return null;
        }
    }
}
