using System.Text.Json;
using CloudOrc.WatchdogAgent.JobsFeed.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.WatchdogAgent.JobsFeed;

/// <summary>
/// The Watchdog's live feed for the admin Jobs page (docs/watchdog-jobs-feed.md). Three independent loops:
/// - every 10 s: POST api/v1/ops-jobs/agent/heartbeat (agents, host, accepted-but-unfinished provisioning jobs);
/// - every 5 s: relay provisioning events the Control Agent has not delivered, report hung jobs ("job.stuck");
/// - every 10 s: GET api/v1/ops-jobs/agent/diagnose-requests, run the read-only checks, POST the results.
/// Each loop has its own <see cref="EndpointGate"/>: an old backend (404) costs one log line and one request per
/// <see cref="JobsFeedOptions.NotFoundBackoffMinutes"/>. Nothing here affects the Watchdog's monitoring/recovery.
/// </summary>
public sealed class JobsFeedService : BackgroundService
{
    public const string HeartbeatRoute = "api/v1/ops-jobs/agent/heartbeat";
    public const string DiagnoseRequestsRoute = "api/v1/ops-jobs/agent/diagnose-requests";

    private readonly JobsFeedOptions _options;
    private readonly IJobsFeedTransport _transport;
    private readonly IControlAgentJobSource _jobs;
    private readonly IAgentStatusSource _status;
    private readonly TimeProvider _time;
    private readonly ILogger<JobsFeedService> _logger;
    private readonly HungJobDetector _detector;
    private readonly DiagnoseRunner _diagnose;
    private readonly EndpointGate _heartbeatGate;
    private readonly EndpointGate _diagnoseGate;
    private readonly EngineEventRelay _relay;

    // diagnose requests already answered (the backend may list one again until it has stored the result)
    private readonly Dictionary<string, DateTimeOffset> _answered = new(StringComparer.Ordinal);

    // results whose POST failed: re-posted, never re-run
    private readonly Dictionary<string, (DateTimeOffset At, string Json)> _unsent = new(StringComparer.Ordinal);

    public JobsFeedService(
        IOptions<JobsFeedOptions> options,
        IJobsFeedTransport transport,
        IControlAgentJobSource jobs,
        IAgentStatusSource status,
        IEnumerable<IDiagnoseCheck> checks,
        TimeProvider time,
        ILogger<JobsFeedService> logger)
    {
        _options = options.Value;
        _transport = transport;
        _jobs = jobs;
        _status = status;
        _time = time;
        _logger = logger;
        _detector = new HungJobDetector(_options);
        _diagnose = new DiagnoseRunner(checks, TimeSpan.FromSeconds(Math.Max(1, _options.DiagnoseCheckTimeoutSeconds)));
        var notFound = TimeSpan.FromMinutes(Math.Max(1, _options.NotFoundBackoffMinutes));
        _heartbeatGate = new EndpointGate("heartbeat", notFound, time, logger);
        _diagnoseGate = new EndpointGate("diagnose-requests", notFound, time, logger);
        _relay = new EngineEventRelay(jobs, transport, _options, new EndpointGate("provisioning events relay", notFound, time, logger), time, logger);
    }

    internal EndpointGate HeartbeatGate => _heartbeatGate;

    internal EndpointGate DiagnoseGate => _diagnoseGate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Jobs feed is switched off (JobsFeed:Enabled=false).");
            return;
        }

        _logger.LogInformation(
            "Jobs feed starting: heartbeat every {Heartbeat}s, relay/stuck check every {Relay}s, diagnose poll every {Diagnose}s.",
            _options.HeartbeatIntervalSeconds, _options.RelayCheckIntervalSeconds, _options.DiagnosePollSeconds);

        await Task.WhenAll(
            LoopAsync("heartbeat", _options.HeartbeatIntervalSeconds, SendHeartbeatOnceAsync, stoppingToken),
            LoopAsync("relay", _options.RelayCheckIntervalSeconds, CheckJobsOnceAsync, stoppingToken),
            LoopAsync("diagnose", _options.DiagnosePollSeconds, PollDiagnoseOnceAsync, stoppingToken)).ConfigureAwait(false);
    }

    private async Task LoopAsync(string name, int intervalSeconds, Func<CancellationToken, Task> once, CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(2, intervalSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await once(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // never let the feed take the Watchdog down
                _logger.LogError(ex, "Jobs feed {Loop} pass failed; next pass in {Seconds}s.", name, interval.TotalSeconds);
            }

            try
            {
                await Task.Delay(interval, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // ------------------------------------------------------------------ heartbeat

    internal async Task SendHeartbeatOnceAsync(CancellationToken cancellationToken)
    {
        if (!_heartbeatGate.IsOpen)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var jobs = _jobs.ReadActiveJobs();
        var stuck = _detector.Evaluate(jobs, _status.ControlAgentRunning(), now);
        var collected = _status.Collect(now);
        var payload = new HeartbeatPayload
        {
            At = now,
            WatchdogVersion = collected.WatchdogVersion,
            Agents = collected.Agents,
            Host = collected.Host,
            RunningJobs = HeartbeatJob.From(jobs, stuck)
        };

        var response = await _transport.PostJsonAsync(HeartbeatRoute, payload.ToJson(), cancellationToken).ConfigureAwait(false);
        _heartbeatGate.Record(response);
    }

    // ------------------------------------------------------------------ relay + hung jobs

    internal async Task CheckJobsOnceAsync(CancellationToken cancellationToken)
    {
        await _relay.RelayPendingAsync(cancellationToken).ConfigureAwait(false);

        var now = _time.GetUtcNow();
        var jobs = _jobs.ReadActiveJobs();
        if (jobs.Count == 0)
        {
            _detector.TakeReportable([], now); // forget old ones
            return;
        }

        var stuck = _detector.Evaluate(jobs, _status.ControlAgentRunning(), now);
        foreach (var due in _detector.TakeReportable(stuck, now))
        {
            var job = jobs.First(j => j.JobId == due.JobId);
            if (!await _relay.SendStuckAsync(due, job, cancellationToken).ConfigureAwait(false))
            {
                _detector.Unmark(due.JobId); // not delivered: try again on a later pass
            }
        }
    }

    // ------------------------------------------------------------------ diagnose

    internal async Task PollDiagnoseOnceAsync(CancellationToken cancellationToken)
    {
        if (!_diagnoseGate.IsOpen)
        {
            return;
        }

        var now = _time.GetUtcNow();
        foreach (var old in _answered.Where(kv => now - kv.Value > TimeSpan.FromHours(1)).Select(kv => kv.Key).ToList())
        {
            _answered.Remove(old);
        }

        foreach (var old in _unsent.Where(kv => now - kv.Value.At > TimeSpan.FromMinutes(10)).Select(kv => kv.Key).ToList())
        {
            _unsent.Remove(old);
        }

        // results that could not be posted last time
        foreach (var (id, pending) in _unsent.ToList())
        {
            if (!await PostResultAsync(id, pending.Json, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        var response = await _transport.GetAsync(DiagnoseRequestsRoute, cancellationToken).ConfigureAwait(false);
        if (!_diagnoseGate.Record(response))
        {
            return;
        }

        List<DiagnoseRequest> requests;
        try
        {
            requests = DiagnoseJson.ParseRequests(response.Body);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning("Diagnose requests could not be read ({Message}).", ex.Message);
            return;
        }

        foreach (var request in requests.Take(10))
        {
            if (_answered.ContainsKey(request.Id) || _unsent.ContainsKey(request.Id))
            {
                continue;
            }

            _logger.LogInformation("Running diagnose request {Id} ({Count} check(s){Job}).",
                request.Id, request.Checks.Count, request.JobId is null ? "" : $", job {request.JobId}");
            var results = await _diagnose.RunAsync(request, cancellationToken).ConfigureAwait(false);
            var json = JsonSerializer.Serialize(new { checks = results, at = _time.GetUtcNow() }, DiagnoseJson.Options);
            _unsent[request.Id] = (_time.GetUtcNow(), json);
            if (!await PostResultAsync(request.Id, json, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    private async Task<bool> PostResultAsync(string id, string json, CancellationToken cancellationToken)
    {
        var response = await _transport.PostJsonAsync($"{DiagnoseRequestsRoute}/{Uri.EscapeDataString(id)}/result", json, cancellationToken).ConfigureAwait(false);
        if (_diagnoseGate.Record(response, duplicateIsSuccess: true))
        {
            _unsent.Remove(id);
            _answered[id] = _time.GetUtcNow();
            return true;
        }

        if (response.StatusCode is 400 or 403 or 410 or 422)
        {
            // the backend will never take it (expired / malformed): drop it, do not re-run
            _logger.LogWarning("Backend refused the result of diagnose request {Id} ({Status}).", id, response.Describe());
            _unsent.Remove(id);
            _answered[id] = _time.GetUtcNow();
            return true;
        }

        return false;
    }
}
