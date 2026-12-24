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

    /// <summary>
    /// TallyGateway:PortConcurrency - calls in flight per (127.0.0.1, port). Tally is single-threaded, so the default is
    /// 1; 1-2 allowed (spec max 2). When unset, the older MaxConcurrentPerPort setting is used.
    /// </summary>
    public int? PortConcurrency { get; set; }

    /// <summary>Older name of <see cref="PortConcurrency"/> (kept so existing appsettings keep working).</summary>
    public int MaxConcurrentPerPort { get; set; } = 1;

    /// <summary>Calls in flight across all ports of this server (protects a shared RDS host with many Tally users).</summary>
    public int MaxConcurrentTotal { get; set; } = 8;

    /// <summary>
    /// TallyGateway:ConnectTimeoutSec - TCP connect timeout to Tally (1-60, default 5). A refused / dead port fails
    /// fast as TALLY_UNREACHABLE (phase connect) instead of eating the whole budget. When unset, ConnectTimeoutSeconds.
    /// </summary>
    public int? ConnectTimeoutSec { get; set; }

    /// <summary>Older name of <see cref="ConnectTimeoutSec"/>.</summary>
    public int ConnectTimeoutSeconds { get; set; } = 5;

    /// <summary>
    /// TallyGateway:PingBeforeDataSec - before a company-scoped request, when the last successful call on that port is
    /// older than this, a cheap "List of Companies" ping (5 s) is sent first, so a frozen Tally (dialog box) or a
    /// company that is not open is reported in seconds instead of after timeoutSec. 0 = never ping (default 60).
    /// </summary>
    public int PingBeforeDataSec { get; set; } = 60;

    /// <summary>
    /// TallyGateway:StuckGraceSec - a call still running timeoutSec + this many seconds after it started is aborted
    /// by the stuck-call watchdog (socket closed, gate released, STUCK_CALL_ABORTED logged). 1-300, default 15.
    /// </summary>
    public int StuckGraceSec { get; set; } = 15;

    /// <summary>
    /// TallyGateway:LogsReadableByUsers - the tally-gateway-*.log files (and a listing of the logs folder) are
    /// readable, never writable, by the local Users group, so a non-admin can send them to support. The Control Agent's
    /// own controlagent-*.log files stay SYSTEM/Administrators only. Default true.
    /// </summary>
    public bool LogsReadableByUsers { get; set; } = true;

    /// <summary>Longest wait for the per-port gate (seconds), also bounded by the command's expiresAt. Default 30.</summary>
    public int QueueWaitMaxSec { get; set; } = 30;

    /// <summary>Daily tally-gateway log files kept (default 14).</summary>
    public int GatewayLogRetainDays { get; set; } = 14;

    /// <summary>Largest size of one tally-gateway log file in MB before it rolls to a numbered file (default 50).</summary>
    public int GatewayLogMaxFileMb { get; set; } = 50;

    /// <summary>How often the Tally port allowlist is re-read even when nothing asks (seconds, default 300).</summary>
    public int PortRescanSeconds { get; set; } = 300;

    public int EffectivePortConcurrency => Math.Clamp(PortConcurrency ?? MaxConcurrentPerPort, 1, 2);

    public int EffectiveConnectTimeoutSec => Math.Clamp(ConnectTimeoutSec ?? ConnectTimeoutSeconds, 1, 60);

    public int EffectiveStuckGraceSec => Math.Clamp(StuckGraceSec, 1, 300);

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
