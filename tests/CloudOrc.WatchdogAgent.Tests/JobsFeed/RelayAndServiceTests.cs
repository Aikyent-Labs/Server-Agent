using System.Text.Json;
using CloudOrc.WatchdogAgent.JobsFeed;
using CloudOrc.WatchdogAgent.JobsFeed.Diagnostics;
using CloudOrc.WatchdogAgent.Tests.Recovery;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CloudOrc.WatchdogAgent.Tests.JobsFeed;

public sealed class RelayAndServiceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(T0);
    private readonly FakeTransport _transport = new();
    private readonly FakeJobSource _source = new();
    private readonly FakeStatus _status = new();
    private readonly HungJobAndGateTests.ListLogger _log = new();

    private EngineEventRelay Relay(JobsFeedOptions? options = null) =>
        new(_source, _transport, options ?? new JobsFeedOptions(), new EndpointGate("relay", TimeSpan.FromMinutes(10), _time, _log), _time, _log);

    private JobsFeedService Service(JobsFeedOptions? options = null, IEnumerable<IDiagnoseCheck>? checks = null) =>
        new(Options.Create(options ?? new JobsFeedOptions()), _transport, _source, _status,
            checks ?? [new FileCheck(), new DiskCheck()], _time, NullLogger<JobsFeedService>.Instance);

    private static PendingEngineEvent Pending(long seq, string jobId, DateTimeOffset createdAt) =>
        new(seq, $"{jobId}:{seq}", jobId, $"api/v1/provisioning/agent/jobs/{jobId}/events",
            $$"""{"eventId":"{{jobId}}:{{seq}}","jobId":"{{jobId}}","sequence":{{seq}},"type":"step.succeeded"}""", createdAt);

    // ------------------------------------------------------------------ relay

    [Fact]
    public async Task Relays_only_events_older_than_the_relay_delay_in_order_with_the_same_body_and_route()
    {
        _source.Pending.Add(Pending(1, "j1", T0.AddSeconds(-30)));
        _source.Pending.Add(Pending(2, "j1", T0.AddSeconds(-6)));
        _source.Pending.Add(Pending(3, "j1", T0.AddSeconds(-1))); // the Control Agent may still be sending it

        var delivered = await Relay().RelayPendingAsync(CancellationToken.None);

        Assert.Equal(2, delivered);
        var posts = _transport.To("api/v1/provisioning/");
        Assert.Equal(2, posts.Count);
        Assert.Equal("api/v1/provisioning/agent/jobs/j1/events", posts[0].Route);
        Assert.Equal(_source.Pending[0].Payload, posts[0].Body);
        Assert.Contains("\"sequence\":2", posts[1].Body);
    }

    [Fact]
    public async Task Relayed_or_duplicate_events_are_not_sent_again_while_still_in_the_outbox()
    {
        _source.Pending.Add(Pending(1, "j1", T0.AddSeconds(-30)));
        _transport.Answers["api/v1/provisioning/"] = () => FakeTransport.Status(409, """{"ok":true,"duplicate":true}""");
        var relay = Relay();

        Assert.Equal(1, await relay.RelayPendingAsync(CancellationToken.None));
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await relay.RelayPendingAsync(CancellationToken.None));
        Assert.Single(_transport.To("api/v1/provisioning/"));
    }

    [Fact]
    public async Task Transient_failure_stops_the_pass_and_backs_off_404_waits_ten_minutes()
    {
        _source.Pending.Add(Pending(1, "j1", T0.AddSeconds(-30)));
        _source.Pending.Add(Pending(2, "j1", T0.AddSeconds(-30)));
        _transport.Answers["api/v1/provisioning/"] = () => FakeTransport.Status(503);
        var relay = Relay();

        Assert.Equal(0, await relay.RelayPendingAsync(CancellationToken.None));
        Assert.Single(_transport.To("api/v1/provisioning/")); // order kept: #2 not tried after #1 failed
        Assert.Equal(0, await relay.RelayPendingAsync(CancellationToken.None));
        Assert.Single(_transport.To("api/v1/provisioning/")); // gate closed

        _time.Advance(TimeSpan.FromSeconds(6));
        _transport.Answers["api/v1/provisioning/"] = () => FakeTransport.Status(404, "<html>offline</html>");
        await relay.RelayPendingAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(9));
        await relay.RelayPendingAsync(CancellationToken.None);
        Assert.Equal(2, _transport.To("api/v1/provisioning/").Count);
    }

    [Fact]
    public async Task Permanently_rejected_event_is_skipped_and_the_next_one_goes()
    {
        _source.Pending.Add(Pending(1, "j1", T0.AddSeconds(-30)));
        _source.Pending.Add(Pending(2, "j1", T0.AddSeconds(-30)));
        var n = 0;
        _transport.Answers["api/v1/provisioning/"] = () => ++n == 1 ? FakeTransport.Status(400) : FakeTransport.Status(200);
        var relay = Relay();

        // #1 is refused for good and skipped, #2 still goes; later passes never send #1 again
        await relay.RelayPendingAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(10));
        await relay.RelayPendingAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(10));
        await relay.RelayPendingAsync(CancellationToken.None);

        var bodies = _transport.To("api/v1/provisioning/").Select(c => c.Body!).ToList();
        Assert.Single(bodies, b => b.Contains("\"sequence\":1"));
        Assert.Single(bodies, b => b.Contains("\"sequence\":2"));
    }

    [Fact]
    public async Task Relay_can_be_switched_off()
    {
        _source.Pending.Add(Pending(1, "j1", T0.AddSeconds(-30)));
        Assert.Equal(0, await Relay(new JobsFeedOptions { RelayEnabled = false }).RelayPendingAsync(CancellationToken.None));
        Assert.Empty(_transport.Calls);
    }

    [Fact]
    public void Stuck_event_keeps_the_sequence_and_touches_no_step()
    {
        var job = Jobs.Running("j1", T0, lastSequence: 12);
        var json = EngineEventRelay.BuildStuckEvent(new StuckJob("j1", "user", "quiet", T0), job, "agent-1", T0.AddMinutes(6));

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("j1:watchdog-stuck:202612181006", root.GetProperty("eventId").GetString());
        Assert.Equal("j1", root.GetProperty("jobId").GetString());
        Assert.Equal(12, root.GetProperty("sequence").GetInt64());
        Assert.Equal("job.stuck", root.GetProperty("type").GetString());
        Assert.Equal("agent-1", root.GetProperty("agentId").GetString());
        Assert.False(root.TryGetProperty("stepKey", out _));
        Assert.Equal("[user] quiet", root.GetProperty("message").GetString());
    }

    // ------------------------------------------------------------------ heartbeat

    [Fact]
    public async Task Heartbeat_has_the_agreed_shape()
    {
        _source.Jobs.Add(Jobs.Running("j1", T0.AddMinutes(-1)));
        _source.Jobs.Add(Jobs.Queued("q1", T0.AddMinutes(-2)));

        await Service().SendHeartbeatOnceAsync(CancellationToken.None);

        var post = Assert.Single(_transport.To(JobsFeedService.HeartbeatRoute));
        Assert.Equal("POST", post.Method);
        using var doc = JsonDocument.Parse(post.Body!);
        var root = doc.RootElement;
        Assert.Equal(T0, root.GetProperty("at").GetDateTimeOffset());
        Assert.Equal("9.9.9", root.GetProperty("watchdogVersion").GetString());

        var agents = root.GetProperty("agents").EnumerateArray().ToList();
        Assert.Equal("serverAgent", agents[0].GetProperty("role").GetString());
        Assert.True(agents[0].GetProperty("running").GetBoolean());
        Assert.Equal(42, agents[0].GetProperty("pid").GetInt32());
        Assert.Equal(100.0, agents[0].GetProperty("memoryMb").GetDouble());
        Assert.Equal("3.0.91", agents[0].GetProperty("version").GetString());
        Assert.Equal("backupAgent", agents[1].GetProperty("role").GetString());
        Assert.False(agents[1].GetProperty("running").GetBoolean());
        Assert.Equal(JsonValueKind.Null, agents[1].GetProperty("version").ValueKind);
        Assert.Equal(JsonValueKind.Null, agents[1].GetProperty("lastProgressAt").ValueKind);

        var host = root.GetProperty("host");
        Assert.Equal(12.5, host.GetProperty("cpuPercent").GetDouble());
        Assert.Equal("C:", host.GetProperty("disks")[0].GetProperty("drive").GetString());
        Assert.Equal(50, host.GetProperty("disks")[0].GetProperty("freeGb").GetDouble());

        var jobs = root.GetProperty("runningJobs").EnumerateArray().ToList();
        Assert.Equal(2, jobs.Count);
        Assert.Equal("j1", jobs[0].GetProperty("jobId").GetString());
        Assert.Equal("user", jobs[0].GetProperty("stepKey").GetString());
        Assert.Equal(T0.AddMinutes(-1), jobs[0].GetProperty("since").GetDateTimeOffset());
        Assert.False(jobs[0].GetProperty("stuck").GetBoolean());
        Assert.Equal(JsonValueKind.Null, jobs[1].GetProperty("stepKey").ValueKind);
        Assert.Equal("queued", jobs[1].GetProperty("state").GetString());
    }

    [Fact]
    public async Task Heartbeat_marks_stuck_jobs()
    {
        _source.Jobs.Add(Jobs.Running("j1", T0.AddMinutes(-10)));

        await Service().SendHeartbeatOnceAsync(CancellationToken.None);

        using var doc = JsonDocument.Parse(_transport.To(JobsFeedService.HeartbeatRoute).Single().Body!);
        var job = doc.RootElement.GetProperty("runningJobs")[0];
        Assert.True(job.GetProperty("stuck").GetBoolean());
        Assert.Contains("no event for 10 min", job.GetProperty("stuckReason").GetString());
    }

    [Fact]
    public async Task Old_backend_404_on_heartbeat_means_one_try_per_ten_minutes()
    {
        _transport.Answers[JobsFeedService.HeartbeatRoute] = () => FakeTransport.Status(404, """{"error":"not found"}""");
        var service = Service();

        for (var i = 0; i < 60; i++) // 10 minutes of 10 s ticks
        {
            await service.SendHeartbeatOnceAsync(CancellationToken.None);
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        Assert.Single(_transport.To(JobsFeedService.HeartbeatRoute));
        await service.SendHeartbeatOnceAsync(CancellationToken.None);
        Assert.Equal(2, _transport.To(JobsFeedService.HeartbeatRoute).Count);
    }

    [Fact]
    public async Task Not_enrolled_sends_nothing_and_does_not_throw()
    {
        _transport.Answers[""] = () => FeedResponse.Unconfigured;
        var service = Service();

        await service.SendHeartbeatOnceAsync(CancellationToken.None);
        await service.PollDiagnoseOnceAsync(CancellationToken.None);
        await service.SendHeartbeatOnceAsync(CancellationToken.None); // gate closed for a minute

        Assert.Equal(2, _transport.Calls.Count);
    }

    // ------------------------------------------------------------------ stuck events

    [Fact]
    public async Task Stuck_job_is_reported_once_per_five_minutes()
    {
        _source.Jobs.Add(Jobs.Running("j1", T0.AddMinutes(-10)));
        var service = Service();

        for (var i = 0; i < 12; i++) // one minute of 5 s passes
        {
            await service.CheckJobsOnceAsync(CancellationToken.None);
            _time.Advance(TimeSpan.FromSeconds(5));
        }

        var stuck = _transport.To("api/v1/provisioning/agent/jobs/j1/events");
        Assert.Single(stuck);
        Assert.Contains("\"type\":\"job.stuck\"", stuck[0].Body);

        _time.Advance(TimeSpan.FromMinutes(5));
        await service.CheckJobsOnceAsync(CancellationToken.None);
        Assert.Equal(2, _transport.To("api/v1/provisioning/agent/jobs/j1/events").Count);
    }

    [Fact]
    public async Task Stuck_events_can_be_switched_off()
    {
        _source.Jobs.Add(Jobs.Running("j1", T0.AddMinutes(-10)));
        await Service(new JobsFeedOptions { SendStuckEvents = false }).CheckJobsOnceAsync(CancellationToken.None);
        Assert.Empty(_transport.Calls);
    }

    // ------------------------------------------------------------------ diagnose

    [Fact]
    public async Task Diagnose_request_is_run_once_and_its_result_posted()
    {
        var file = Path.GetTempFileName();
        try
        {
            var body = JsonSerializer.Serialize(new
            {
                success = true,
                data = new
                {
                    requests = new object[]
                    {
                        new
                        {
                            id = "r 1",
                            jobId = "j1",
                            checks = new object[]
                            {
                                new { kind = "file", @params = new { path = file } },
                                new { kind = "registryDump", @params = new { } }
                            }
                        }
                    }
                }
            });
            _transport.Answers[JobsFeedService.DiagnoseRequestsRoute] = () => FakeTransport.Status(200, body);
            _transport.Answers[JobsFeedService.DiagnoseRequestsRoute + "/"] = () => FakeTransport.Status(200);
            var service = Service();

            await service.PollDiagnoseOnceAsync(CancellationToken.None);
            await service.PollDiagnoseOnceAsync(CancellationToken.None); // listed again: not run again

            var results = _transport.To(JobsFeedService.DiagnoseRequestsRoute + "/");
            var post = Assert.Single(results);
            Assert.Equal("api/v1/ops-jobs/agent/diagnose-requests/r%201/result", post.Route);
            using var doc = JsonDocument.Parse(post.Body!);
            var checks = doc.RootElement.GetProperty("checks").EnumerateArray().ToList();
            Assert.Equal("file", checks[0].GetProperty("kind").GetString());
            Assert.True(checks[0].GetProperty("ok").GetBoolean());
            Assert.True(checks[0].GetProperty("evidence").GetProperty("exists").GetBoolean());
            Assert.Equal("registryDump", checks[1].GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Null, checks[1].GetProperty("ok").ValueKind);
            Assert.Equal("unsupported", checks[1].GetProperty("detail").GetString());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Failed_result_post_is_retried_without_running_the_checks_again()
    {
        var runs = 0;
        var counting = new CountingCheck(() => runs++);
        _transport.Answers[JobsFeedService.DiagnoseRequestsRoute] = () => FakeTransport.Status(200,
            """{"requests":[{"id":"r1","jobId":null,"checks":[{"kind":"count","params":{}}]}]}""");
        var postOk = false;
        _transport.Answers[JobsFeedService.DiagnoseRequestsRoute + "/"] = () => postOk ? FakeTransport.Status(200) : FakeTransport.Status(502);
        var service = Service(checks: [counting]);

        await service.PollDiagnoseOnceAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(10));
        postOk = true;
        await service.PollDiagnoseOnceAsync(CancellationToken.None);
        await service.PollDiagnoseOnceAsync(CancellationToken.None);

        Assert.Equal(1, runs);
        Assert.Equal(2, _transport.To(JobsFeedService.DiagnoseRequestsRoute + "/").Count);
    }

    private sealed class CountingCheck(Action onRun) : IDiagnoseCheck
    {
        public string Kind => "count";

        public Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken)
        {
            onRun();
            return Task.FromResult(new DiagnoseCheckResult { Kind = Kind, Ok = true, Detail = "ran" });
        }
    }
}
