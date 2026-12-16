using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudOrc.Agent.Contracts.Provisioning;

/// <summary>
/// Provisioning Engine (per-server lanes, phase 1 = agent side).
///
/// The backend sends ONE typed command per provisioning job (customer setup, new user, server publish)
/// instead of dozens of separate PowerShell scripts. The job is a list of steps; the agent stores it on
/// disk, runs the steps itself (several jobs at once in FAST / NORMAL / HEAVY slots), retries a failed
/// step, survives restarts and reports every step + a heartbeat through the durable outbox.
///
/// A step is either NATIVE (folder, ACL, local user, local group, group member, installer cache, disk
/// check: done in C# on every Windows Server from 2012 to 2025) or "powershell" (the exact script the
/// backend runs today, so the result on the server stays the same while logic moves step by step).
/// Wire strings must match the backend (backend/src/modules/provisioningEngine, phase 2).
/// </summary>
public static class ProvisioningProtocol
{
    /// <summary>Durable job events (step started/succeeded/failed, heartbeat, job done) - agent-authenticated POST.</summary>
    public static string EventsRoute(string jobId) => $"api/v1/provisioning/agent/jobs/{Uri.EscapeDataString(jobId)}/events";

    /// <summary>Largest accepted job spec (all steps, scripts included), in characters.</summary>
    public const int MaxSpecChars = 2_000_000;

    public const int MaxSteps = 200;

    public const int MaxStepOutputChars = 4_000;

    /// <summary>
    /// Output kept for an "execCompatible" powershell step (the backend reads it like a powershell-exec result:
    /// JSON, user lists...). Same order of size as the old path; larger output is cut at the end.
    /// </summary>
    public const int MaxExecOutputChars = 1_000_000;

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public static class ProvisioningCommandTypes
{
    /// <summary>Store a job durably and run it (idempotent on jobId).</summary>
    public const string Submit = "provision.job.submit";

    /// <summary>Snapshot of one job and its steps (answers "is it still running?").</summary>
    public const string Status = "provision.job.status";

    /// <summary>Stop a job at the next safe point (between steps; a running step finishes).</summary>
    public const string Cancel = "provision.job.cancel";

    /// <summary>Re-run a failed job from its failed steps (done steps are kept).</summary>
    public const string Retry = "provision.job.retry";

    /// <summary>Engine snapshot: slots, queue, drain state, server pressure, Watchdog report.</summary>
    public const string EngineStatus = "provision.engine.status";

    /// <summary>Start no new job (running ones finish) - maintenance / before an update.</summary>
    public const string Drain = "provision.engine.drain";

    /// <summary>Leave drain mode.</summary>
    public const string Resume = "provision.engine.resume";

    public static bool IsProvisioning(string? commandType) =>
        commandType is Submit or Status or Cancel or Retry or EngineStatus or Drain or Resume;
}

public static class ProvisioningCapabilities
{
    /// <summary>Advertised in HELLO: this agent runs the Provisioning Engine (provision.* commands).</summary>
    public const string EngineV1 = "provision.engine.v1";
}

/// <summary>What the job is for (drives default slot + priority; the steps decide the actual work).</summary>
public static class ProvisioningJobKinds
{
    public const string Customer = "customer";
    public const string User = "user";
    public const string Publish = "publish";
    public const string Other = "other";

    public static bool IsKnown(string? kind) => kind is Customer or User or Publish or Other;
}

/// <summary>
/// Slot classes. FAST = short interactive work a person is waiting for (user create, password);
/// NORMAL = customer setup steps; HEAVY = installers / server publish (Windows Installer runs one at a time).
/// </summary>
public static class ProvisioningSlotClasses
{
    public const string Fast = "fast";
    public const string Normal = "normal";
    public const string Heavy = "heavy";

    public static bool IsKnown(string? value) => value is Fast or Normal or Heavy;

    public static string DefaultForJobKind(string? kind) => kind switch
    {
        ProvisioningJobKinds.User => Fast,
        ProvisioningJobKinds.Publish => Heavy,
        _ => Normal
    };
}

public static class ProvisioningStepKinds
{
    /// <summary>Create folders (all parents) if missing.</summary>
    public const string FolderEnsure = "folder.ensure";

    /// <summary>Add an allow rule for an account/group on a folder (optionally cut inheritance).</summary>
    public const string AclGrant = "acl.grant";

    /// <summary>Create a local Windows user, or set the password / flags of an existing one.</summary>
    public const string UserEnsure = "user.ensure";

    /// <summary>Create a local group (e.g. CC_&lt;customer&gt;) if missing.</summary>
    public const string GroupEnsure = "group.ensure";

    /// <summary>Put a user into local groups (e.g. the built-in sign-in group sid:S-1-5-32-555 + CC_&lt;customer&gt;).</summary>
    public const string GroupAddMember = "group.add-member";

    /// <summary>Copy an installer into the local cache once (SHA-256 checked); later jobs reuse it.</summary>
    public const string InstallerCache = "installer.cache";

    /// <summary>Fail fast with a clear message when a drive has too little free space.</summary>
    public const string DiskCheck = "disk.check";

    /// <summary>Run a backend-supplied script (today's exact provisioning logic) in the runspace pool.</summary>
    public const string PowerShell = "powershell";

    public static bool IsKnown(string? kind) =>
        kind is FolderEnsure or AclGrant or UserEnsure or GroupEnsure or GroupAddMember or InstallerCache or DiskCheck or PowerShell;
}

/// <summary>Well-known lock names a step can hold (one holder at a time per server).</summary>
public static class ProvisioningLocks
{
    /// <summary>TSplus AppControl.ini edits.</summary>
    public const string AppControl = "appcontrol";

    public const string Firewall = "firewall";

    /// <summary>Windows Installer / setup programs: also waits while another msiexec install is running.</summary>
    public const string Installer = "installer";
}

public static class ProvisioningJobStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsTerminal(string? state) => state is Succeeded or Failed or Cancelled;
}

public static class ProvisioningStepStates
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    /// <summary>Not run: the job was cancelled or an earlier required step failed.</summary>
    public const string Skipped = "skipped";

    public static bool IsTerminal(string? state) => state is Succeeded or Failed or Skipped;
}

public static class ProvisioningEventTypes
{
    public const string JobAccepted = "job.accepted";
    public const string JobStarted = "job.started";
    public const string JobResumed = "job.resumed";
    public const string JobHeartbeat = "job.heartbeat";
    public const string StepStarted = "step.started";
    public const string StepSucceeded = "step.succeeded";
    public const string StepRetrying = "step.retrying";
    public const string StepFailed = "step.failed";
    public const string StepSkipped = "step.skipped";
    public const string JobSucceeded = "job.succeeded";
    public const string JobFailed = "job.failed";
    public const string JobCancelled = "job.cancelled";

    public static bool IsTerminal(string? type) => type is JobSucceeded or JobFailed or JobCancelled;
}

public static class ProvisioningReasonCodes
{
    public const string Disabled = "PROVISIONING_DISABLED";
    public const string SpecInvalid = "PROVISIONING_SPEC_INVALID";
    public const string ScriptStepsDisabled = "SCRIPT_STEPS_DISABLED";
    public const string JobNotFound = "JOB_NOT_FOUND";
    public const string JobConflict = "JOB_ID_CONFLICT";
    public const string Draining = "ENGINE_DRAINING";
    public const string StepTimeout = "STEP_TIMEOUT";
    public const string StepHung = "STEP_HUNG";
    public const string StepError = "STEP_ERROR";
    public const string DependencyFailed = "DEPENDENCY_FAILED";
    public const string Cancelled = "CANCELLED";
    public const string DiskLow = "DISK_SPACE_LOW";
    public const string HashMismatch = "INSTALLER_HASH_MISMATCH";
    public const string AgentRestarted = "AGENT_RESTARTED";
    public const string StateUnavailable = "LOCAL_STATE_UNAVAILABLE";
}

/// <summary>Parameters of <see cref="ProvisioningCommandTypes.Submit"/>: the whole job.</summary>
public sealed class ProvisioningJobSpec
{
    /// <summary>Backend job id (provisioning_jobs.id). Re-sending the same id never runs it twice.</summary>
    [JsonPropertyName("jobId")] public string? JobId { get; init; }

    /// <summary><see cref="ProvisioningJobKinds"/>.</summary>
    [JsonPropertyName("kind")] public string? Kind { get; init; }

    /// <summary>Default slot for the job's steps (<see cref="ProvisioningSlotClasses"/>); derived from kind when empty.</summary>
    [JsonPropertyName("slotClass")] public string? SlotClass { get; init; }

    /// <summary>Higher runs first (0 = normal). Critical/user work uses a higher value than background work.</summary>
    [JsonPropertyName("priority")] public int Priority { get; init; }

    /// <summary>Fairness key (customer / partner id): jobs of one key never starve jobs of another key.</summary>
    [JsonPropertyName("customerKey")] public string? CustomerKey { get; init; }

    /// <summary>Human label for logs / admin panel ("Sharma Traders - 2 users + Tally").</summary>
    [JsonPropertyName("label")] public string? Label { get; init; }

    /// <summary>Free correlation data echoed back in events (subscriptionId, customerId...). Never secrets.</summary>
    [JsonPropertyName("context")] public Dictionary<string, string>? Context { get; init; }

    [JsonPropertyName("steps")] public List<ProvisioningStepSpec> Steps { get; init; } = [];
}

public sealed class ProvisioningStepSpec
{
    /// <summary>Unique inside the job, e.g. "folders", "user:rahul", "tally".</summary>
    [JsonPropertyName("key")] public string? Key { get; init; }

    /// <summary><see cref="ProvisioningStepKinds"/>.</summary>
    [JsonPropertyName("kind")] public string? Kind { get; init; }

    [JsonPropertyName("label")] public string? Label { get; init; }

    /// <summary>Backend progress catalog key this step belongs to (workspace_folders, windows_users, tally_install...).</summary>
    [JsonPropertyName("progressKey")] public string? ProgressKey { get; init; }

    /// <summary>Keys of steps that must have succeeded first. No dependencies = may run in parallel with others.</summary>
    [JsonPropertyName("dependsOn")] public List<string>? DependsOn { get; init; }

    /// <summary>Overrides the job's slot class for this step (e.g. the Tally install inside a customer job = heavy).</summary>
    [JsonPropertyName("slotClass")] public string? SlotClass { get; init; }

    /// <summary>Attempts including the first (1-5, default 3).</summary>
    [JsonPropertyName("maxAttempts")] public int? MaxAttempts { get; init; }

    /// <summary>Per attempt (10-7200 s, default 300).</summary>
    [JsonPropertyName("timeoutSeconds")] public int? TimeoutSeconds { get; init; }

    /// <summary><see cref="ProvisioningLocks"/> (or any other name) held while the step runs.</summary>
    [JsonPropertyName("locks")] public List<string>? Locks { get; init; }

    /// <summary>When true a final failure of this step does not fail the job (dependants are still skipped).</summary>
    [JsonPropertyName("optional")] public bool Optional { get; init; }

    /// <summary>Kind-specific parameters (see the *StepParameters classes).</summary>
    [JsonPropertyName("parameters")] public JsonElement Parameters { get; init; }
}

// ------------------------------------------------------------------ native step parameters

public sealed class FolderEnsureParameters
{
    [JsonPropertyName("paths")] public List<string> Paths { get; init; } = [];
}

public sealed class AclGrantParameters
{
    [JsonPropertyName("path")] public string? Path { get; init; }

    /// <summary>Account or group: "NAME", "MACHINE\NAME", or "sid:S-1-5-32-555".</summary>
    [JsonPropertyName("identity")] public string? Identity { get; init; }

    /// <summary>read | readExecute | modify | fullControl.</summary>
    [JsonPropertyName("rights")] public string? Rights { get; init; }

    /// <summary>true (default) = applies to sub-folders and files ((OI)(CI)).</summary>
    [JsonPropertyName("inherit")] public bool Inherit { get; init; } = true;

    /// <summary>Cut inheritance from the parent, keeping copies of the inherited rules.</summary>
    [JsonPropertyName("disableInheritance")] public bool DisableInheritance { get; init; }

    /// <summary>Accounts/groups whose explicit rules are removed from this folder first.</summary>
    [JsonPropertyName("removeIdentities")] public List<string>? RemoveIdentities { get; init; }
}

public sealed class UserEnsureParameters
{
    [JsonPropertyName("username")] public string? Username { get; init; }

    /// <summary>Set on create; on an existing user only when <see cref="ResetPasswordIfExists"/> is true.</summary>
    [JsonPropertyName("password")] public string? Password { get; init; }

    [JsonPropertyName("fullName")] public string? FullName { get; init; }

    [JsonPropertyName("description")] public string? Description { get; init; }

    [JsonPropertyName("resetPasswordIfExists")] public bool ResetPasswordIfExists { get; init; } = true;

    /// <summary>
    /// Account options: null = on create the default (as today's scripts: password expires per policy, user may change
    /// it, enabled); on an existing user null leaves the option as it is (e.g. a suspended user stays disabled).
    /// </summary>
    [JsonPropertyName("passwordNeverExpires")] public bool? PasswordNeverExpires { get; init; }

    [JsonPropertyName("userCannotChangePassword")] public bool? UserCannotChangePassword { get; init; }

    /// <summary>true = make sure the account is enabled, false = disabled, null = enabled on create / unchanged otherwise.</summary>
    [JsonPropertyName("enable")] public bool? Enable { get; init; }

    /// <summary>true = fail when the account already exists (new-seat flows that must not take over an account).</summary>
    [JsonPropertyName("failIfExists")] public bool FailIfExists { get; init; }
}

public sealed class GroupEnsureParameters
{
    [JsonPropertyName("name")] public string? Name { get; init; }

    [JsonPropertyName("description")] public string? Description { get; init; }
}

public sealed class GroupAddMemberParameters
{
    [JsonPropertyName("username")] public string? Username { get; init; }

    /// <summary>Group names or "sid:..." (built-in sign-in group = "sid:S-1-5-32-555", works on every OS language).</summary>
    [JsonPropertyName("groups")] public List<string> Groups { get; init; } = [];
}

public sealed class InstallerCacheParameters
{
    /// <summary>Local path or UNC share of the installer (e.g. the MasterApps copy).</summary>
    [JsonPropertyName("source")] public string? Source { get; init; }

    /// <summary>Expected SHA-256 (hex). Required: a wrong or half-copied installer is never used.</summary>
    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }

    /// <summary>File name in the cache folder (default: source file name).</summary>
    [JsonPropertyName("fileName")] public string? FileName { get; init; }
}

public sealed class DiskCheckParameters
{
    /// <summary>Drive letter ("E", "E:" or "E:\").</summary>
    [JsonPropertyName("drive")] public string? Drive { get; init; }

    [JsonPropertyName("minFreeMb")] public long MinFreeMb { get; init; }
}

public sealed class PowerShellStepParameters
{
    [JsonPropertyName("script")] public string? Script { get; init; }

    /// <summary>A line containing this text means success even if the error stream has entries (optional).</summary>
    [JsonPropertyName("successMarker")] public string? SuccessMarker { get; init; }

    /// <summary>
    /// true = behave exactly like the old powershell-exec command, so the backend can move an existing script onto the
    /// engine unchanged: success = no error record (exit code is reported, not judged), the full output and the error
    /// text go back to the backend (event + job status), nothing is redacted or shortened to the last lines.
    /// </summary>
    [JsonPropertyName("execCompatible")] public bool ExecCompatible { get; init; }
}

// ------------------------------------------------------------------ other command parameters

public sealed class ProvisioningJobRef
{
    [JsonPropertyName("jobId")] public string? JobId { get; init; }
}

public sealed class ProvisioningDrainParameters
{
    [JsonPropertyName("reason")] public string? Reason { get; init; }
}

// ------------------------------------------------------------------ events + snapshots

/// <summary>Body of POST <see cref="ProvisioningProtocol.EventsRoute"/> (one event; the backend de-duplicates on eventId).</summary>
public sealed class ProvisioningJobEvent
{
    [JsonPropertyName("eventId")] public required string EventId { get; init; }

    [JsonPropertyName("jobId")] public required string JobId { get; init; }

    /// <summary>Per-job increasing number: the backend ignores an event older than the last one it applied.</summary>
    [JsonPropertyName("sequence")] public long Sequence { get; init; }

    [JsonPropertyName("type")] public required string Type { get; init; }

    [JsonPropertyName("agentId")] public string? AgentId { get; init; }

    [JsonPropertyName("at")] public DateTimeOffset At { get; init; }

    [JsonPropertyName("jobState")] public string? JobState { get; init; }

    [JsonPropertyName("stepKey")] public string? StepKey { get; init; }

    [JsonPropertyName("progressKey")] public string? ProgressKey { get; init; }

    [JsonPropertyName("stepState")] public string? StepState { get; init; }

    [JsonPropertyName("attempt")] public int? Attempt { get; init; }

    [JsonPropertyName("reasonCode")] public string? ReasonCode { get; init; }

    [JsonPropertyName("message")] public string? Message { get; init; }

    /// <summary>Last lines of the step output (capped, secrets redacted). Full output for execCompatible steps.</summary>
    [JsonPropertyName("output")] public string? Output { get; init; }

    /// <summary>Error stream text of an execCompatible step (like powershell-exec "error").</summary>
    [JsonPropertyName("stderr")] public string? Stderr { get; init; }

    /// <summary>Exit code the script asked for (execCompatible steps), else null.</summary>
    [JsonPropertyName("exitCode")] public int? ExitCode { get; init; }

    [JsonPropertyName("durationMs")] public long? DurationMs { get; init; }

    /// <summary>Done / total steps when the event was written.</summary>
    [JsonPropertyName("stepsDone")] public int? StepsDone { get; init; }

    [JsonPropertyName("stepsTotal")] public int? StepsTotal { get; init; }

    /// <summary>Steps running right now (heartbeat).</summary>
    [JsonPropertyName("runningSteps")] public List<string>? RunningSteps { get; init; }

    [JsonPropertyName("context")] public Dictionary<string, string>? Context { get; init; }
}

public sealed class ProvisioningStepSnapshot
{
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    [JsonPropertyName("label")] public string? Label { get; init; }
    [JsonPropertyName("progressKey")] public string? ProgressKey { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("attempts")] public int Attempts { get; init; }
    [JsonPropertyName("startedAt")] public DateTimeOffset? StartedAt { get; init; }
    [JsonPropertyName("endedAt")] public DateTimeOffset? EndedAt { get; init; }
    [JsonPropertyName("reasonCode")] public string? ReasonCode { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }

    /// <summary>Only for execCompatible steps (so the backend can recover a result it missed as an event).</summary>
    [JsonPropertyName("output")] public string? Output { get; init; }
    [JsonPropertyName("stderr")] public string? Stderr { get; init; }
    [JsonPropertyName("exitCode")] public int? ExitCode { get; init; }
}

public sealed class ProvisioningJobSnapshot
{
    [JsonPropertyName("jobId")] public required string JobId { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }
    [JsonPropertyName("label")] public string? Label { get; init; }
    [JsonPropertyName("state")] public required string State { get; init; }
    [JsonPropertyName("priority")] public int Priority { get; init; }
    [JsonPropertyName("createdAt")] public DateTimeOffset CreatedAt { get; init; }
    [JsonPropertyName("startedAt")] public DateTimeOffset? StartedAt { get; init; }
    [JsonPropertyName("endedAt")] public DateTimeOffset? EndedAt { get; init; }
    [JsonPropertyName("cancelRequested")] public bool CancelRequested { get; init; }
    [JsonPropertyName("reasonCode")] public string? ReasonCode { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
    [JsonPropertyName("steps")] public List<ProvisioningStepSnapshot> Steps { get; init; } = [];
}

public sealed class ProvisioningSlotUsage
{
    [JsonPropertyName("class")] public required string Class { get; init; }
    [JsonPropertyName("capacity")] public int Capacity { get; init; }
    [JsonPropertyName("effectiveCapacity")] public int EffectiveCapacity { get; init; }
    [JsonPropertyName("inUse")] public int InUse { get; init; }
}

public sealed class ProvisioningEngineSnapshot
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("draining")] public bool Draining { get; init; }
    [JsonPropertyName("drainReason")] public string? DrainReason { get; init; }
    [JsonPropertyName("degraded")] public bool Degraded { get; init; }
    [JsonPropertyName("queuedJobs")] public int QueuedJobs { get; init; }
    [JsonPropertyName("runningJobs")] public int RunningJobs { get; init; }
    [JsonPropertyName("slots")] public List<ProvisioningSlotUsage> Slots { get; init; } = [];
    [JsonPropertyName("runningSteps")] public List<string> RunningSteps { get; init; } = [];
    [JsonPropertyName("osBuild")] public int? OsBuild { get; init; }
    [JsonPropertyName("osName")] public string? OsName { get; init; }

    /// <summary>Latest Watchdog server snapshot (raw JSON object) when fresh, else null.</summary>
    [JsonPropertyName("serverSnapshot")] public JsonElement? ServerSnapshot { get; init; }

    /// <summary>Recent Watchdog recoveries (raw JSON array), else null.</summary>
    [JsonPropertyName("watchdogRecoveries")] public JsonElement? WatchdogRecoveries { get; init; }

    [JsonPropertyName("generatedAt")] public DateTimeOffset GeneratedAt { get; init; }
}

/// <summary>
/// Written by the Control Agent's engine every few seconds; read by the Watchdog to see that the engine loop
/// is alive (a service can be "Running" while its engine is stuck).
/// </summary>
public sealed class ProvisioningEngineHeartbeat
{
    [JsonPropertyName("writtenAt")] public DateTimeOffset WrittenAt { get; init; }
    [JsonPropertyName("pid")] public int Pid { get; init; }
    [JsonPropertyName("runningSteps")] public int RunningSteps { get; init; }
    [JsonPropertyName("queuedJobs")] public int QueuedJobs { get; init; }

    /// <summary>true = a step ignored its stop request (hung native call): a restart is the only clean fix.</summary>
    [JsonPropertyName("degraded")] public bool Degraded { get; init; }
    [JsonPropertyName("degradedReason")] public string? DegradedReason { get; init; }
}

/// <summary>Watchdog's 30-second view of the server (server-snapshot.json). The engine reads it to adapt slots.</summary>
public sealed class ServerSnapshot
{
    [JsonPropertyName("measuredAt")] public DateTimeOffset MeasuredAt { get; init; }
    [JsonPropertyName("cpuPercent")] public double? CpuPercent { get; init; }
    [JsonPropertyName("totalMemoryMb")] public long? TotalMemoryMb { get; init; }
    [JsonPropertyName("availableMemoryMb")] public long? AvailableMemoryMb { get; init; }
    [JsonPropertyName("installerBusy")] public bool InstallerBusy { get; init; }
    [JsonPropertyName("rebootPending")] public bool RebootPending { get; init; }
    [JsonPropertyName("rebootPendingReasons")] public List<string>? RebootPendingReasons { get; init; }
    [JsonPropertyName("drives")] public List<ServerDriveSnapshot> Drives { get; init; } = [];
    [JsonPropertyName("services")] public List<ServerServiceSnapshot> Services { get; init; } = [];
    [JsonPropertyName("osBuild")] public int? OsBuild { get; init; }
    [JsonPropertyName("osName")] public string? OsName { get; init; }
}

public sealed class ServerDriveSnapshot
{
    [JsonPropertyName("letter")] public required string Letter { get; init; }
    [JsonPropertyName("totalMb")] public long TotalMb { get; init; }
    [JsonPropertyName("freeMb")] public long FreeMb { get; init; }
}

public sealed class ServerServiceSnapshot
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("status")] public required string Status { get; init; }
}

/// <summary>One Watchdog recovery (recovery-history.json keeps the last 20).</summary>
public sealed class WatchdogRecoveryRecord
{
    [JsonPropertyName("at")] public DateTimeOffset At { get; init; }
    [JsonPropertyName("reason")] public required string Reason { get; init; }
    [JsonPropertyName("restartIssued")] public bool RestartIssued { get; init; }
    [JsonPropertyName("healthyAfter")] public bool HealthyAfter { get; init; }
}
