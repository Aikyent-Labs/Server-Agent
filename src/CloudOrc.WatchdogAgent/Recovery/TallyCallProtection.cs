namespace CloudOrc.WatchdogAgent.Recovery;

/// <summary>
/// The Control Agent reports until when its running Tally calls may legitimately run (their own limit + the stuck
/// grace). Before that instant a restart is deferred; after it the agent's stuck-call watchdog has aborted them, so a
/// restart is allowed again. A protection more than 10 minutes ahead is treated as bogus (clock jump) and ignored.
/// </summary>
public static class TallyCallProtection
{
    public static readonly TimeSpan MaxProtection = TimeSpan.FromMinutes(10);

    /// <returns>How much longer to wait, or null when a restart is allowed now.</returns>
    public static TimeSpan? Defer(DateTimeOffset? protectedUntil, DateTimeOffset now)
    {
        if (protectedUntil is not { } until)
        {
            return null;
        }

        var left = until - now;
        return left > TimeSpan.Zero && left <= MaxProtection ? left : null;
    }
}
