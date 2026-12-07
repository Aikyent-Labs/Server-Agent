namespace CloudOrc.ControlAgent.Tally;

/// <summary>
/// "TallyGateway" section: the typed Tally HTTP gateway (+ inventory watcher, governor) (tally.http.post) used by the Integration Bridge.
/// The agent only ever POSTs to 127.0.0.1 on a port that is either listed here or currently owned by a running
/// Tally process - never to remote-management, remote-session, SSH or any other local service.
/// Separate from <see cref="TallyOptions"/> ("Tally" = the hosted WhatsApp Tally Connector): two independent switches.
/// </summary>
public sealed class TallyGatewayOptions
{
    public const string SectionName = "TallyGateway";

    /// <summary>Master switch. Off = the capability is not advertised and the handler is not registered.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Ports always allowed (in 1024-65535), e.g. a Tally that runs as a service under another name.</summary>
    public int[] AllowedPorts { get; set; } = [];

    /// <summary>Also allow ports a running Tally process is listening on right now (TCP table + process name).</summary>
    public bool AllowDiscoveredTallyPorts { get; set; } = true;

    /// <summary>Process names (without .exe) that count as Tally for the discovered-port allowlist.</summary>
    public string[] ProcessNames { get; set; } = ["tally", "tallyprime"];

    /// <summary>How long the discovered port list is reused before the TCP table is read again.</summary>
    public int PortDiscoveryCacheSeconds { get; set; } = 15;

    /// <summary>Calls in flight per Tally port. Tally answers one request at a time; spec allows at most 2.</summary>
    public int MaxConcurrentPerPort { get; set; } = 1;

    /// <summary>Calls in flight across all ports of this server (protects a shared RDS host with many Tally users).</summary>
    public int MaxConcurrentTotal { get; set; } = 8;

    /// <summary>TCP connect timeout to Tally; a refused / dead port fails fast instead of eating the whole budget.</summary>
    public int ConnectTimeoutSeconds { get; set; } = 5;

    /// <summary>
    /// Optional HMAC key (base64 or hex, at least 32 bytes) shared with the API (TALLY_AGENT_COMMAND_HMAC_KEY).
    /// The command envelope is already ECDSA-signed when the agent holds the backend's command key; this adds the
    /// per-request signature of spec §5.
    /// </summary>
    public string? CommandHmacKey { get; set; }

    /// <summary>When a key is configured, accept requests that carry no signature (rollout period only).</summary>
    public bool AllowUnsignedWhenKeyConfigured { get; set; }

    /// <summary>Results whose body is larger than this are stored in the durable inbox without the body.</summary>
    public int InboxBodyRetainBytes { get; set; } = 256 * 1024;

    /// <summary>Machine CPU % above which only half the total Tally slots are used (governor). 0 = off.</summary>
    public double CpuSoftLimitPercent { get; set; } = 85;

    /// <summary>Machine CPU % above which only one Tally call runs at a time.</summary>
    public double CpuHardLimitPercent { get; set; } = 95;

    /// <summary>Push TALLY_INVENTORY (loaded companies + AlterIDs per Tally instance) to the backend.</summary>
    public bool InventoryEnabled { get; set; } = true;

    /// <summary>How often running Tally instances are asked for their company list (seconds, 10-600).</summary>
    public int InventoryIntervalSeconds { get; set; } = 30;

    /// <summary>An unchanged inventory is re-sent this often so the backend knows it is fresh (seconds, 60-3600).</summary>
    public int InventoryHeartbeatSeconds { get; set; } = 300;

    /// <summary>Timeout of one company-list request (seconds, 5-60).</summary>
    public int InventoryTimeoutSeconds { get; set; } = 10;
}
