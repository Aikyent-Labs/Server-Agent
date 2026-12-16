namespace CloudOrc.ControlAgent.Provisioning;

/// <summary>
/// "Provisioning" section of appsettings.json. The engine is harmless when enabled: it does nothing until the
/// backend sends a provision.job.submit command (phase 2), and the old powershell-exec path is untouched.
/// </summary>
public sealed class ProvisioningOptions
{
    public const string SectionName = "Provisioning";

    public bool Enabled { get; set; } = true;

    /// <summary>Short interactive work (user create, password). Someone is waiting on screen.</summary>
    public int FastSlots { get; set; } = 1;

    /// <summary>Customer setup steps of different customers at the same time.</summary>
    public int NormalSlots { get; set; } = 2;

    /// <summary>Installers / server publish. Windows Installer runs one install at a time.</summary>
    public int HeavySlots { get; set; } = 1;

    /// <summary>PowerShell runspaces kept open and reused (reset between steps).</summary>
    public int RunspacePoolSize { get; set; } = 4;

    /// <summary>Accept "powershell" steps (backend-supplied scripts). Also requires ControlAgent.PowerShellExecEnabled.</summary>
    public bool AllowScriptSteps { get; set; } = true;

    /// <summary>Largest script of one powershell step (characters).</summary>
    public int MaxScriptChars { get; set; } = 512_000;

    /// <summary>Heartbeat event per running job, and engine heartbeat file for the Watchdog.</summary>
    public int HeartbeatSeconds { get; set; } = 10;

    /// <summary>Wait before attempt 2, 3, 4... of a failed step (last value repeats).</summary>
    public int[] RetryBackoffSeconds { get; set; } = [5, 15, 45];

    /// <summary>After a timeout the step is asked to stop; if it has not stopped after this grace it is "hung".</summary>
    public int HungGraceSeconds { get; set; } = 60;

    /// <summary>Server busy (Watchdog snapshot): NORMAL slots shrink to 1 above this total CPU.</summary>
    public double BusyCpuPercent { get; set; } = 85;

    /// <summary>Server busy: NORMAL slots shrink to 1 below this much free memory.</summary>
    public long BusyAvailableMemoryMb { get; set; } = 1024;

    /// <summary>A Watchdog snapshot older than this is ignored.</summary>
    public int SnapshotMaxAgeSeconds { get; set; } = 120;

    /// <summary>An "installer" step waits at most this long for another msiexec install to finish, then runs anyway.</summary>
    public int InstallerBusyMaxWaitSeconds { get; set; } = 600;

    /// <summary>Finished jobs are deleted after this many days.</summary>
    public int RetentionDays { get; set; } = 7;

    /// <summary>The spec (may hold passwords) of a failed/cancelled job is wiped after this many hours (retry window).</summary>
    public int FailedSpecRetentionHours { get; set; } = 24;

    /// <summary>Watchdog's server snapshot (server-snapshot.json).</summary>
    public string WatchdogSnapshotPath { get; set; } = @"C:\ProgramData\CloudOrc\WatchdogAgent\server-snapshot.json";

    /// <summary>Watchdog's recovery history (recovery-history.json).</summary>
    public string WatchdogRecoveryHistoryPath { get; set; } = @"C:\ProgramData\CloudOrc\WatchdogAgent\recovery-history.json";

    /// <summary>Overrides the default folder (&lt;ControlAgent data&gt;\provisioning). Tests only.</summary>
    public string? DataDirectoryOverride { get; set; }
}
