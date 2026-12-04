namespace CloudOrc.TallyConnector.Outbox;

public enum DispatchAction
{
    /// <summary>2xx - mark the items sent with the server's per-item status.</summary>
    Success,

    /// <summary>Offline / 408 / 429 / 5xx - keep the items and try again after Delay.</summary>
    Retry,

    /// <summary>401 - stop dispatching; the connector must be re-activated.</summary>
    StopReactivationRequired,

    /// <summary>Other 4xx - the server will never accept this batch as is; mark it rejected.</summary>
    Reject,
}

public sealed record DispatchDecision(DispatchAction Action, TimeSpan Delay);

/// <summary>
/// Pure retry decision for a CloudOrc API outcome. Exponential backoff 5 s · 2^n capped at 15 min with up
/// to 20 % jitter; 429 / 503 honour Retry-After (clamped to 1 s .. 1 h).
/// </summary>
public static class BackoffPolicy
{
    public static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MinRetryAfter = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

    /// <param name="statusCode">HTTP status, 0 = no answer (network error / timeout).</param>
    /// <param name="retryAfter">Retry-After header value, if any.</param>
    /// <param name="consecutiveFailures">Failures before this one (0 for the first failure).</param>
    /// <param name="jitter">0..1 random fraction (0 = deterministic).</param>
    public static DispatchDecision Decide(int statusCode, TimeSpan? retryAfter, int consecutiveFailures, double jitter = 0)
    {
        if (statusCode is >= 200 and < 300)
        {
            return new DispatchDecision(DispatchAction.Success, TimeSpan.Zero);
        }

        if (statusCode == 401)
        {
            return new DispatchDecision(DispatchAction.StopReactivationRequired, TimeSpan.Zero);
        }

        if (statusCode is 429 or 503)
        {
            var delay = retryAfter is { } ra
                ? Clamp(ra, MinRetryAfter, MaxRetryAfter)
                : Exponential(consecutiveFailures, jitter);
            return new DispatchDecision(DispatchAction.Retry, delay);
        }

        if (statusCode is 0 or 408 or 425 or >= 500)
        {
            return new DispatchDecision(DispatchAction.Retry, Exponential(consecutiveFailures, jitter));
        }

        // 403 (connector disabled / plan) is treated as transient: an admin can re-enable it server-side.
        if (statusCode == 403)
        {
            return new DispatchDecision(DispatchAction.Retry, MaxDelay);
        }

        return new DispatchDecision(DispatchAction.Reject, TimeSpan.Zero);
    }

    public static TimeSpan Exponential(int consecutiveFailures, double jitter = 0)
    {
        var n = Math.Clamp(consecutiveFailures, 0, 30);
        var seconds = Math.Min(BaseDelay.TotalSeconds * Math.Pow(2, n), MaxDelay.TotalSeconds);
        seconds += seconds * 0.2 * Math.Clamp(jitter, 0, 1);
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxDelay.TotalSeconds * 1.2));
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
        value < min ? min : value > max ? max : value;
}
