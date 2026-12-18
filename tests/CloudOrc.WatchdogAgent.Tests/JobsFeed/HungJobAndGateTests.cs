using CloudOrc.WatchdogAgent.JobsFeed;
using CloudOrc.WatchdogAgent.Tests.Recovery;
using Microsoft.Extensions.Logging;

namespace CloudOrc.WatchdogAgent.Tests.JobsFeed;

public sealed class HungJobAndGateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Running_step_within_its_limit_is_not_stuck()
    {
        var detector = new HungJobDetector(new JobsFeedOptions { StuckStepMinutes = 5 });
        Assert.Empty(detector.Evaluate([Jobs.Running("j1", T0)], controlAgentRunning: true, T0.AddMinutes(4)));
    }

    [Fact]
    public void Running_step_quiet_past_its_limit_is_stuck_and_names_the_step()
    {
        var detector = new HungJobDetector(new JobsFeedOptions { StuckStepMinutes = 5 });
        var stuck = Assert.Single(detector.Evaluate([Jobs.Running("j1", T0)], true, T0.AddMinutes(6)));

        Assert.Equal("j1", stuck.JobId);
        Assert.Equal("user", stuck.StepKey);
        Assert.Contains("'user' (user.ensure)", stuck.Reason);
        Assert.Contains("limit 5 min", stuck.Reason);
    }

    [Fact]
    public void Per_kind_limit_overrides_the_default()
    {
        var options = new JobsFeedOptions { StuckStepMinutes = 5 };
        options.StuckStepMinutesByKind["installer.cache"] = 30;
        var detector = new HungJobDetector(options);
        var job = Jobs.Running("j1", T0, "tally", "installer.cache");

        Assert.Empty(detector.Evaluate([job], true, T0.AddMinutes(20)));
        Assert.Single(detector.Evaluate([job], true, T0.AddMinutes(31)));
    }

    [Fact]
    public void Queued_job_is_never_stuck_while_the_agent_runs_but_every_job_is_when_the_agent_is_down()
    {
        var detector = new HungJobDetector(new JobsFeedOptions());
        var queued = Jobs.Queued("q1", T0);

        Assert.Empty(detector.Evaluate([queued], true, T0.AddHours(3)));

        var down = detector.Evaluate([queued, Jobs.Running("j1", T0)], controlAgentRunning: false, T0.AddSeconds(10));
        Assert.Equal(2, down.Count);
        Assert.All(down, s => Assert.Equal("Control Agent process is not running", s.Reason));
    }

    [Fact]
    public void Stuck_report_is_throttled_per_job_and_forgotten_when_the_job_recovers()
    {
        var detector = new HungJobDetector(new JobsFeedOptions { StuckReportRepeatMinutes = 5 });
        var stuck = new List<StuckJob> { new("j1", "user", "r", T0) };

        Assert.Single(detector.TakeReportable(stuck, T0));
        Assert.Empty(detector.TakeReportable(stuck, T0.AddMinutes(2)));
        Assert.Single(detector.TakeReportable(stuck, T0.AddMinutes(5)));

        detector.TakeReportable([], T0.AddMinutes(6)); // recovered
        Assert.Single(detector.TakeReportable(stuck, T0.AddMinutes(7)));

        detector.Unmark("j1"); // report did not reach the backend
        Assert.Single(detector.TakeReportable(stuck, T0.AddMinutes(7)));
    }

    [Fact]
    public void Gate_closes_for_the_not_found_backoff_after_a_404_and_logs_it_once()
    {
        var time = new ManualTimeProvider(T0);
        var log = new ListLogger();
        var gate = new EndpointGate("heartbeat", TimeSpan.FromMinutes(10), time, log);

        Assert.False(gate.Record(FakeTransport.Status(404)));
        Assert.False(gate.IsOpen);
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.False(gate.IsOpen);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(gate.IsOpen);

        Assert.False(gate.Record(FakeTransport.Status(404)));
        Assert.Single(log.Lines, l => l.Contains("404"));

        time.Advance(TimeSpan.FromMinutes(10));
        Assert.True(gate.Record(FakeTransport.Status(200)));
        Assert.True(gate.IsOpen);
    }

    [Fact]
    public void Gate_backs_off_exponentially_on_errors_and_logs_once_per_streak()
    {
        var time = new ManualTimeProvider(T0);
        var log = new ListLogger();
        var gate = new EndpointGate("relay", TimeSpan.FromMinutes(10), time, log);

        gate.Record(new FeedResponse(null, null, "network error"));
        Assert.Equal(T0.AddSeconds(5), gate.ClosedUntil);
        time.Advance(TimeSpan.FromSeconds(5));
        gate.Record(FakeTransport.Status(503));
        Assert.Equal(time.GetUtcNow().AddSeconds(10), gate.ClosedUntil);
        for (var i = 0; i < 20; i++)
        {
            gate.Record(FakeTransport.Status(503));
        }

        Assert.Equal(time.GetUtcNow().AddMinutes(5), gate.ClosedUntil); // capped
        Assert.Single(log.Lines, l => l.Contains("failed"));
        Assert.True(gate.Record(FakeTransport.Status(409), duplicateIsSuccess: true));
    }

    internal sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add($"{logLevel}: {formatter(state, exception)}");
            }
        }
    }
}
