using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudOrc.Agent.Contracts.DriveGuard;

/// <summary>
/// Drive Guard: every customer Windows user on a CloudOrc server must see exactly two drives in Tally -
/// C: and one allowed data drive (the virtual SUBST letter for provisioned customers, the physical drive for
/// migrated ones). The backend owns the policy (who may see which letter); the Control Agent keeps it true:
/// at sign-in, on a timer, when the policy changes and when the Tally launcher asks. Wire strings must match
/// the backend (backend/src/modules/driveGuard).
/// </summary>
public static class DriveGuardProtocol
{
    /// <summary>GET: this server's policy (agent-authenticated).</summary>
    public const string PolicyRoute = "api/v1/remote-workspace/agent/drive-policy";

    /// <summary>POST: per-user status (only changes) + heartbeat.</summary>
    public const string StatusRoute = "api/v1/remote-workspace/agent/drive-guard/status";

    /// <summary>Local pipe the Tally launcher (CloudeLaunchTally.ps1) calls before it starts Tally.</summary>
    public const string PipeName = "CloudOrc.DriveGuard";

    public const int MaxPipeMessageBytes = 16 * 1024;

    public const string ActionCheck = "check";

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public static class DriveGuardCommandTypes
{
    /// <summary>The policy changed (provisioning, migration, drive change): fetch it and check now.</summary>
    public const string Refresh = "drive.guard.refresh";

    public static bool IsDriveGuard(string? commandType) => commandType is Refresh;
}

public static class DriveGuardCapabilities
{
    /// <summary>Advertised in HELLO: this agent runs the Drive Guard and its launcher pipe.</summary>
    public const string GuardV1 = "drive.guard.v1";
}

public static class DriveGuardModes
{
    /// <summary>Provisioned customer: C: + its SUBST letter; its physical volume is hidden.</summary>
    public const string Virtual = "virtual";

    /// <summary>Migrated customer: C: + its physical data drive; no virtual letter.</summary>
    public const string Physical = "physical";
}

public static class DriveGuardLaunchModes
{
    /// <summary>A wrong drive list is reported, Tally still starts (UAT / first rollout).</summary>
    public const string Warn = "warn";

    /// <summary>A wrong drive list that cannot be fixed stops Tally ("contact support").</summary>
    public const string Block = "block";
}

public static class DriveGuardStates
{
    public const string Ok = "OK";
    public const string Fixed = "FIXED";
    public const string Warning = "WARNING";
    public const string Failed = "FAILED";
}

public static class DriveGuardIssueCodes
{
    public const string UserNotFound = "USER_NOT_FOUND";
    public const string DenyMissing = "DENY_MISSING";
    public const string DenyFailed = "DENY_FAILED";
    public const string AllowedDenied = "ALLOWED_DRIVE_DENIED";
    public const string StraySubst = "STRAY_SUBST";
    public const string StraySubstRemoved = "STRAY_SUBST_REMOVED";
    public const string ForeignSubstDenied = "FOREIGN_SUBST_DENIED";
    public const string TallyDataOnPhysical = "TALLY_DATA_ON_PHYSICAL";
    public const string LaunchWrongDrives = "LAUNCH_WRONG_DRIVES";
    public const string NoVolumes = "NO_VOLUMES";
}

/// <summary>Body of GET <see cref="DriveGuardProtocol.PolicyRoute"/>.</summary>
public sealed class DriveGuardPolicy
{
    /// <summary>Hash of the content: the agent re-checks every user when it changes.</summary>
    [JsonPropertyName("revision")] public string? Revision { get; init; }

    /// <summary>false = the guard does nothing on this server (kill switch, no agent restart).</summary>
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }

    /// <summary><see cref="DriveGuardLaunchModes"/>.</summary>
    [JsonPropertyName("launchMode")] public string? LaunchMode { get; init; }

    /// <summary>Remove machine-wide SUBST letters that belong to no customer (else only reported).</summary>
    [JsonPropertyName("removeStraySubst")] public bool RemoveStraySubst { get; init; }

    /// <summary>Routine check interval (60-600 s; default 90).</summary>
    [JsonPropertyName("intervalSeconds")] public int IntervalSeconds { get; init; }

    [JsonPropertyName("users")] public IReadOnlyList<DriveGuardUserPolicy> Users { get; init; } = [];

    /// <summary>
    /// Folders that belong to customers on this server (workspace roots and their C:\ProgramData\Cloude\Mounts
    /// junctions). A machine-wide SUBST letter pointing at one of them is a customer's letter (denied for every
    /// other user); one pointing anywhere else on a data drive belongs to no customer (stray).
    /// </summary>
    [JsonPropertyName("customerFolders")] public IReadOnlyList<string> CustomerFolders { get; init; } = [];
}

public sealed class DriveGuardUserPolicy
{
    /// <summary>Local Windows account name (sam, no domain).</summary>
    [JsonPropertyName("username")] public string? Username { get; init; }

    [JsonPropertyName("customerId")] public string? CustomerId { get; init; }

    /// <summary><see cref="DriveGuardModes"/>.</summary>
    [JsonPropertyName("mode")] public string? Mode { get; init; }

    /// <summary>The one data drive this user may see besides C: (virtual letter or physical drive).</summary>
    [JsonPropertyName("allowedLetter")] public string? AllowedLetter { get; init; }

    /// <summary>The physical volume that holds the workspace (hidden in virtual mode).</summary>
    [JsonPropertyName("physicalLetter")] public string? PhysicalLetter { get; init; }

    /// <summary>The customer's workspace folder on the physical volume.</summary>
    [JsonPropertyName("workspaceRoot")] public string? WorkspaceRoot { get; init; }
}

/// <summary>Body of POST <see cref="DriveGuardProtocol.StatusRoute"/>.</summary>
public sealed class DriveGuardStatusReport
{
    [JsonPropertyName("agentVersion")] public string? AgentVersion { get; init; }

    [JsonPropertyName("policyRevision")] public string? PolicyRevision { get; init; }

    /// <summary>STARTUP | CHANGE | HEARTBEAT | LAUNCH.</summary>
    [JsonPropertyName("reason")] public string? Reason { get; init; }

    [JsonPropertyName("checkedAt")] public DateTimeOffset CheckedAt { get; init; }

    /// <summary>Real volumes the agent sees (letters).</summary>
    [JsonPropertyName("volumes")] public IReadOnlyList<string> Volumes { get; init; } = [];

    /// <summary>Machine-wide SUBST letters: "K=H:\org\cust".</summary>
    [JsonPropertyName("machineSubst")] public IReadOnlyList<string> MachineSubst { get; init; } = [];

    /// <summary>Server-level issues (stray letters, no volumes).</summary>
    [JsonPropertyName("serverIssues")] public IReadOnlyList<DriveGuardIssue> ServerIssues { get; init; } = [];

    /// <summary>Users whose result changed (all users on STARTUP).</summary>
    [JsonPropertyName("users")] public IReadOnlyList<DriveGuardUserStatus> Users { get; init; } = [];

    /// <summary>Total users checked in the last round.</summary>
    [JsonPropertyName("userCount")] public int UserCount { get; init; }

    /// <summary>Wall time of the last full round (ms).</summary>
    [JsonPropertyName("roundMs")] public long RoundMs { get; init; }
}

public sealed class DriveGuardUserStatus
{
    [JsonPropertyName("username")] public string? Username { get; init; }

    /// <summary><see cref="DriveGuardStates"/>.</summary>
    [JsonPropertyName("state")] public string? State { get; init; }

    [JsonPropertyName("mode")] public string? Mode { get; init; }

    [JsonPropertyName("allowedLetters")] public IReadOnlyList<string> AllowedLetters { get; init; } = [];

    /// <summary>Volume roots this user is denied on after the check.</summary>
    [JsonPropertyName("hiddenLetters")] public IReadOnlyList<string> HiddenLetters { get; init; } = [];

    /// <summary>What the check changed ("deny:E", "remove-deny:F").</summary>
    [JsonPropertyName("fixed")] public IReadOnlyList<string> Fixed { get; init; } = [];

    [JsonPropertyName("issues")] public IReadOnlyList<DriveGuardIssue> Issues { get; init; } = [];

    /// <summary>Drives the launcher saw in the user's session (launch reports only).</summary>
    [JsonPropertyName("launchVisible")] public IReadOnlyList<string>? LaunchVisible { get; init; }

    [JsonPropertyName("checkedAt")] public DateTimeOffset CheckedAt { get; init; }
}

public sealed class DriveGuardIssue
{
    [JsonPropertyName("code")] public string? Code { get; init; }

    [JsonPropertyName("letter")] public string? Letter { get; init; }

    [JsonPropertyName("detail")] public string? Detail { get; init; }
}

/// <summary>One JSON line from the launcher. The caller's identity comes from the OS, never from here.</summary>
public sealed class DriveGuardPipeRequest
{
    [JsonPropertyName("action")] public string? Action { get; init; }

    /// <summary>Drive letters the launcher can open in the user's session (what Tally will list).</summary>
    [JsonPropertyName("visible")] public IReadOnlyList<string>? Visible { get; init; }

    /// <summary>true on the launcher's second (final) check after a fix: a wrong list is then reported.</summary>
    [JsonPropertyName("final")] public bool Final { get; init; }
}

public static class DriveGuardVerdicts
{
    /// <summary>Exactly the allowed drives: start Tally.</summary>
    public const string Ok = "ok";

    /// <summary>Something was fixed now: the launcher must look again and send a final check.</summary>
    public const string Recheck = "recheck";

    /// <summary>Still wrong after the fix.</summary>
    public const string Wrong = "wrong";

    /// <summary>This user has no drive policy (admin, partner seat, guard off): start Tally.</summary>
    public const string NotManaged = "not_managed";
}

public sealed class DriveGuardPipeResponse
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }

    /// <summary><see cref="DriveGuardVerdicts"/>.</summary>
    [JsonPropertyName("verdict")] public string? Verdict { get; init; }

    /// <summary><see cref="DriveGuardLaunchModes"/>: what the launcher does on <see cref="DriveGuardVerdicts.Wrong"/>.</summary>
    [JsonPropertyName("launchMode")] public string? LaunchMode { get; init; }

    [JsonPropertyName("allowed")] public IReadOnlyList<string> Allowed { get; init; } = [];

    /// <summary>Letters the user may not see but did.</summary>
    [JsonPropertyName("unexpected")] public IReadOnlyList<string> Unexpected { get; init; } = [];

    /// <summary>Allowed letters the user could not see.</summary>
    [JsonPropertyName("missing")] public IReadOnlyList<string> Missing { get; init; } = [];

    [JsonPropertyName("message")] public string? Message { get; init; }
}
