namespace CloudOrc.WatchdogAgent.JobsFeed;

public sealed record StuckJob(string JobId, string? StepKey, string Reason, DateTimeOffset QuietSince);

/// <summary>
/// Decides which accepted-but-unfinished provisioning jobs look hung:
/// - the Control Agent process is not running while the job is queued/running, or
/// - a running job's current (or next) step has produced no event for longer than its limit
///   (<see cref="JobsFeedOptions.StuckStepMinutes"/>, per kind via <see cref="JobsFeedOptions.StuckStepMinutesByKind"/>).
/// Informational only: the Watchdog never cancels or restarts anything because of it.
/// <see cref="TakeReportable"/> throttles the "job.stuck" event to once per job per
/// <see cref="JobsFeedOptions.StuckReportRepeatMinutes"/>.
/// </summary>
public sealed class HungJobDetector(JobsFeedOptions options)
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _lastReported = new(StringComparer.Ordinal);

    public IReadOnlyList<StuckJob> Evaluate(IReadOnlyList<ActiveJob> jobs, bool controlAgentRunning, DateTimeOffset now)
    {
        var stuck = new List<StuckJob>();
        foreach (var job in jobs)
        {
            var quietSince = job.LastActivityAt;
            if (!controlAgentRunning)
            {
                stuck.Add(new StuckJob(job.JobId, job.RunningStep?.StepKey, "Control Agent process is not running", quietSince));
                continue;
            }

            if (job.State != "running")
            {
                continue; // waiting in the queue is normal
            }

            var step = job.RunningStep ?? job.Steps.FirstOrDefault(s => s.State == "pending");
            var limit = LimitFor(step?.Kind);
            var quiet = now - quietSince;
            if (quiet <= limit)
            {
                continue;
            }

            var reason = job.RunningStep is { } running
                ? $"step '{running.StepKey}' ({running.Kind}) has produced no event for {(int)quiet.TotalMinutes} min (limit {(int)limit.TotalMinutes} min)"
                : $"job is running but no step has started or finished for {(int)quiet.TotalMinutes} min (limit {(int)limit.TotalMinutes} min)";
            stuck.Add(new StuckJob(job.JobId, job.RunningStep?.StepKey, reason, quietSince));
        }

        return stuck;
    }

    /// <summary>Stuck jobs not reported within the repeat window; marks them reported. Forgets jobs no longer stuck.</summary>
    public IReadOnlyList<StuckJob> TakeReportable(IReadOnlyList<StuckJob> stuck, DateTimeOffset now)
    {
        var repeat = TimeSpan.FromMinutes(Math.Max(1, options.StuckReportRepeatMinutes));
        lock (_sync)
        {
            foreach (var gone in _lastReported.Keys.Where(k => stuck.All(s => s.JobId != k)).ToList())
            {
                _lastReported.Remove(gone);
            }

            var due = new List<StuckJob>();
            foreach (var job in stuck)
            {
                if (_lastReported.TryGetValue(job.JobId, out var at) && now - at < repeat)
                {
                    continue;
                }

                _lastReported[job.JobId] = now;
                due.Add(job);
            }

            return due;
        }
    }

    /// <summary>The report did not reach the backend: make the job due again.</summary>
    public void Unmark(string jobId)
    {
        lock (_sync)
        {
            _lastReported.Remove(jobId);
        }
    }

    internal TimeSpan LimitFor(string? kind)
    {
        var minutes = kind is not null && options.StuckStepMinutesByKind.TryGetValue(kind, out var byKind) && byKind > 0
            ? byKind
            : options.StuckStepMinutes;
        return TimeSpan.FromMinutes(Math.Max(1, minutes));
    }
}
