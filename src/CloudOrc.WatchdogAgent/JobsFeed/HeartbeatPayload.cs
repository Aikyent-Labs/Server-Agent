using System.Text.Json;
using System.Text.Json.Serialization;
using CloudOrc.WatchdogAgent.ControlAgentManagement;

namespace CloudOrc.WatchdogAgent.JobsFeed;

/// <summary>Body of POST api/v1/ops-jobs/agent/heartbeat (every <see cref="JobsFeedOptions.HeartbeatIntervalSeconds"/>).</summary>
public sealed class HeartbeatPayload
{
    [JsonPropertyName("at")] public DateTimeOffset At { get; init; }
    [JsonPropertyName("watchdogVersion")] public string WatchdogVersion { get; init; } = "";
    [JsonPropertyName("agents")] public List<HeartbeatAgent> Agents { get; init; } = [];
    [JsonPropertyName("host")] public HeartbeatHost Host { get; init; } = new();
    [JsonPropertyName("runningJobs")] public List<HeartbeatJob> RunningJobs { get; init; } = [];

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        // nulls are part of the contract ("version": null), so they are written
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
}

public sealed class HeartbeatAgent
{
    public const string ServerAgent = "serverAgent";
    public const string BackupAgent = "backupAgent";

    [JsonPropertyName("role")] public string Role { get; init; } = "";
    [JsonPropertyName("running")] public bool Running { get; init; }
    [JsonPropertyName("version")] public string? Version { get; init; }
    [JsonPropertyName("pid")] public int? Pid { get; init; }
    [JsonPropertyName("cpuPercent")] public double? CpuPercent { get; init; }
    [JsonPropertyName("memoryMb")] public double? MemoryMb { get; init; }
    [JsonPropertyName("lastProgressAt")] public DateTimeOffset? LastProgressAt { get; init; }

    public static HeartbeatAgent From(string role, ProcessResourceSnapshot sample, string? version, DateTimeOffset? lastProgressAt) => new()
    {
        Role = role,
        Running = sample.IsRunning,
        Version = sample.IsRunning ? version : null,
        Pid = sample.IsRunning ? sample.ProcessId : null,
        CpuPercent = sample.CpuPercent,
        MemoryMb = sample.WorkingSetBytes is { } ws ? Math.Round(ws / 1024.0 / 1024.0, 1) : null,
        LastProgressAt = lastProgressAt
    };
}

public sealed class HeartbeatHost
{
    [JsonPropertyName("cpuPercent")] public double? CpuPercent { get; init; }
    [JsonPropertyName("memoryUsedPercent")] public double? MemoryUsedPercent { get; init; }
    [JsonPropertyName("disks")] public List<HeartbeatDisk> Disks { get; init; } = [];

    public static double? UsedPercent(long? totalMb, long? availableMb) =>
        totalMb is > 0 && availableMb is { } a ? Math.Round(100.0 * (totalMb.Value - a) / totalMb.Value, 1) : null;
}

public sealed class HeartbeatDisk
{
    [JsonPropertyName("drive")] public string Drive { get; init; } = "";
    [JsonPropertyName("freeGb")] public double FreeGb { get; init; }
    [JsonPropertyName("totalGb")] public double TotalGb { get; init; }
}

public sealed class HeartbeatJob
{
    [JsonPropertyName("jobId")] public string JobId { get; init; } = "";
    [JsonPropertyName("stepKey")] public string? StepKey { get; init; }
    [JsonPropertyName("since")] public DateTimeOffset? Since { get; init; }

    /// <summary>"queued" / "running" (additive to the agreed contract).</summary>
    [JsonPropertyName("state")] public string? State { get; init; }

    [JsonPropertyName("stuck")] public bool Stuck { get; init; }
    [JsonPropertyName("stuckReason")] public string? StuckReason { get; init; }

    public static List<HeartbeatJob> From(IReadOnlyList<ActiveJob> jobs, IReadOnlyList<StuckJob> stuck) =>
        jobs.Select(j =>
        {
            var s = stuck.FirstOrDefault(x => x.JobId == j.JobId);
            var step = j.RunningStep;
            return new HeartbeatJob
            {
                JobId = j.JobId,
                StepKey = step?.StepKey,
                Since = step?.StartedAt ?? j.StartedAt ?? j.CreatedAt,
                State = j.State,
                Stuck = s is not null,
                StuckReason = s?.Reason
            };
        }).ToList();
}
