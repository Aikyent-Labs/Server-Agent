using System.Collections.Concurrent;
using CloudOrc.WatchdogAgent.ControlAgentManagement;
using CloudOrc.WatchdogAgent.JobsFeed;

namespace CloudOrc.WatchdogAgent.Tests.JobsFeed;

internal sealed class FakeTransport : IJobsFeedTransport
{
    public ConcurrentQueue<(string Method, string Route, string? Body)> Calls { get; } = new();

    /// <summary>Answer per route prefix (longest match wins); default 200 "{}".</summary>
    public Dictionary<string, Func<FeedResponse>> Answers { get; } = new(StringComparer.Ordinal);

    public string? AgentId { get; set; } = "agent-1";

    public Task<FeedResponse> GetAsync(string route, CancellationToken cancellationToken)
    {
        Calls.Enqueue(("GET", route, null));
        return Task.FromResult(Answer(route));
    }

    public Task<FeedResponse> PostJsonAsync(string route, string json, CancellationToken cancellationToken)
    {
        Calls.Enqueue(("POST", route, json));
        return Task.FromResult(Answer(route));
    }

    public List<(string Method, string Route, string? Body)> To(string routePrefix) =>
        Calls.Where(c => c.Route.StartsWith(routePrefix, StringComparison.Ordinal)).ToList();

    private FeedResponse Answer(string route)
    {
        var match = Answers.Keys.Where(k => route.StartsWith(k, StringComparison.Ordinal)).OrderByDescending(k => k.Length).FirstOrDefault();
        return match is null ? new FeedResponse(200, "{}", null) : Answers[match]();
    }

    public static FeedResponse Status(int code, string body = "{}") => new(code, body, null);
}

internal sealed class FakeJobSource : IControlAgentJobSource
{
    public List<ActiveJob> Jobs { get; } = [];

    public List<PendingEngineEvent> Pending { get; } = [];

    public IReadOnlyList<ActiveJob> ReadActiveJobs() => Jobs;

    public IReadOnlyList<PendingEngineEvent> ReadPendingEngineEvents(DateTimeOffset createdBefore, int limit) =>
        Pending.Where(p => p.CreatedAt <= createdBefore).OrderBy(p => p.OutboxSequence).Take(limit).ToList();
}

internal sealed class FakeStatus : IAgentStatusSource
{
    public bool Running { get; set; } = true;

    public bool ControlAgentRunning() => Running;

    public HeartbeatPayload Collect(DateTimeOffset now) => new()
    {
        At = now,
        WatchdogVersion = "9.9.9",
        Agents =
        [
            HeartbeatAgent.From(HeartbeatAgent.ServerAgent,
                Running ? new ProcessResourceSnapshot { IsRunning = true, ProcessId = 42, CpuPercent = 1.5, WorkingSetBytes = 100L * 1024 * 1024 } : ProcessResourceSnapshot.NotRunning,
                "3.0.91", now),
            HeartbeatAgent.From(HeartbeatAgent.BackupAgent, ProcessResourceSnapshot.NotRunning, "x", null)
        ],
        Host = new HeartbeatHost { CpuPercent = 12.5, MemoryUsedPercent = 40, Disks = [new HeartbeatDisk { Drive = "C:", FreeGb = 50, TotalGb = 100 }] }
    };
}

internal static class Jobs
{
    public static ActiveJob Running(string id, DateTimeOffset stepStartedAt, string stepKey = "user", string kind = "user.ensure", long lastSequence = 7) =>
        new(id, "running", stepStartedAt.AddMinutes(-1), stepStartedAt.AddMinutes(-1), lastSequence,
        [
            new ActiveStep("folder", "folder.ensure", "succeeded", stepStartedAt.AddMinutes(-1), stepStartedAt.AddSeconds(-30)),
            new ActiveStep(stepKey, kind, "running", stepStartedAt, null),
            new ActiveStep("groups", "group.add-member", "pending", null, null)
        ]);

    public static ActiveJob Queued(string id, DateTimeOffset createdAt) =>
        new(id, "queued", createdAt, null, 1, [new ActiveStep("a", "folder.ensure", "pending", null, null)]);
}
