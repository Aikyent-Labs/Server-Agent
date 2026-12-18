namespace CloudOrc.WatchdogAgent.JobsFeed;

/// <summary>
/// "JobsFeed" section of appsettings.json: the Watchdog's live feed for the admin Jobs page (heartbeat, relay of
/// undelivered provisioning events, hung-job reports, read-only diagnose checks). See docs/watchdog-jobs-feed.md.
/// Everything here is additive: an old backend (404 on the ops-jobs routes) only makes the feed back off.
/// </summary>
public sealed class JobsFeedOptions
{
    public const string SectionName = "JobsFeed";

    /// <summary>Master switch. Off = the Watchdog behaves exactly as before.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The Control Agent's data folder (enrollment.dat, state\agent-state.db, provisioning\provisioning.db).</summary>
    public string ControlAgentDataDirectory { get; set; } = @"C:\ProgramData\CloudOrc\ControlAgent";

    /// <summary>
    /// HTTPS control-plane base URL. Empty = the same address the Control Agent uses (from its enrollment:
    /// ApiBaseUrl, else derived from the enrolled WebSocket URL).
    /// </summary>
    public string? BackendUrlOverride { get; set; }

    /// <summary>Allow an http:// backend (development only, same meaning as BackendConnection:DevelopmentAllowInsecureWs).</summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>Windows service of the Backup Agent (reported in the heartbeat; never touched).</summary>
    public string BackupAgentServiceName { get; set; } = "CloudOrcBackupAgent";

    public int HeartbeatIntervalSeconds { get; set; } = 10;

    /// <summary>How often undelivered provisioning events and hung jobs are checked.</summary>
    public int RelayCheckIntervalSeconds { get; set; } = 5;

    /// <summary>An engine event still in the Control Agent's outbox after this long is sent by the Watchdog itself.</summary>
    public int RelayAfterSeconds { get; set; } = 5;

    /// <summary>Send undelivered events (off = heartbeat / stuck report only).</summary>
    public bool RelayEnabled { get; set; } = true;

    /// <summary>A running step without any event for longer than this is reported as stuck.</summary>
    public int StuckStepMinutes { get; set; } = 5;

    /// <summary>Per step kind overrides of <see cref="StuckStepMinutes"/> (e.g. "installer.cache": 30, "powershell": 20).</summary>
    public Dictionary<string, int> StuckStepMinutesByKind { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The same job is reported stuck at most once per this many minutes.</summary>
    public int StuckReportRepeatMinutes { get; set; } = 5;

    /// <summary>Also post a "job.stuck" event to the engine events endpoint (the heartbeat always carries the flag).</summary>
    public bool SendStuckEvents { get; set; } = true;

    public int DiagnosePollSeconds { get; set; } = 10;

    public int DiagnoseCheckTimeoutSeconds { get; set; } = 20;

    /// <summary>After a 404 (backend without the ops-jobs routes) the feature is retried after this many minutes.</summary>
    public int NotFoundBackoffMinutes { get; set; } = 10;

    public int HttpTimeoutSeconds { get; set; } = 15;

    public string EnrollmentFilePath => Path.Combine(ControlAgentDataDirectory, "enrollment.dat");

    public string AgentStateDatabasePath => Path.Combine(ControlAgentDataDirectory, "state", "agent-state.db");

    public string ProvisioningDatabasePath => Path.Combine(ControlAgentDataDirectory, "provisioning", "provisioning.db");
}
