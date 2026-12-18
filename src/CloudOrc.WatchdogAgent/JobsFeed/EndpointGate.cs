using Microsoft.Extensions.Logging;

namespace CloudOrc.WatchdogAgent.JobsFeed;

/// <summary>
/// Keeps one feed feature (heartbeat, diagnose, relay...) quiet against a backend that does not have it:
/// a 404 closes the gate for <c>notFoundBackoff</c> and is logged once (not again until the route has worked);
/// other failures back off exponentially (capped) and are logged at most once per failure streak.
/// </summary>
public sealed class EndpointGate(string name, TimeSpan notFoundBackoff, TimeProvider time, ILogger logger)
{
    private static readonly TimeSpan MaxFailureBackoff = TimeSpan.FromMinutes(5);

    private DateTimeOffset _closedUntil;
    private int _failures;
    private bool _notFoundLogged;

    public string Name => name;

    public bool IsOpen => time.GetUtcNow() >= _closedUntil;

    public DateTimeOffset ClosedUntil => _closedUntil;

    /// <summary>Feeds one response in. Returns true when the call counts as done (2xx, or 409 when <paramref name="duplicateIsSuccess"/>).</summary>
    public bool Record(FeedResponse response, bool duplicateIsSuccess = false)
    {
        if (response.IsSuccess || (duplicateIsSuccess && response.IsDuplicate))
        {
            if (_failures > 0 || _notFoundLogged)
            {
                logger.LogInformation("Jobs feed '{Name}' reaches the backend again.", name);
            }

            _failures = 0;
            _notFoundLogged = false;
            _closedUntil = DateTimeOffset.MinValue;
            return true;
        }

        if (response.NotConfigured)
        {
            // Not enrolled: the link source already logged it once. Look again in a minute.
            _closedUntil = time.GetUtcNow() + TimeSpan.FromMinutes(1);
            return false;
        }

        if (response.IsNotFound)
        {
            if (!_notFoundLogged)
            {
                _notFoundLogged = true;
                logger.LogInformation(
                    "Backend has no '{Name}' route yet (404); the Watchdog tries again every {Minutes} min.",
                    name, notFoundBackoff.TotalMinutes);
            }

            _closedUntil = time.GetUtcNow() + notFoundBackoff;
            return false;
        }

        _failures++;
        if (_failures == 1)
        {
            logger.LogWarning("Jobs feed '{Name}' failed ({Status}); backing off.", name, response.Describe());
        }

        var seconds = Math.Min(MaxFailureBackoff.TotalSeconds, 5 * Math.Pow(2, Math.Min(_failures - 1, 10)));
        _closedUntil = time.GetUtcNow() + TimeSpan.FromSeconds(seconds);
        return false;
    }
}
