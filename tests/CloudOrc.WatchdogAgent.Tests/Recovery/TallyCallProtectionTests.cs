using CloudOrc.WatchdogAgent.Recovery;

namespace CloudOrc.WatchdogAgent.Tests.Recovery;

public sealed class TallyCallProtectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NoTallyCall_RestartAllowed() => Assert.Null(TallyCallProtection.Defer(null, Now));

    [Fact]
    public void RunningInsideItsLimit_RestartDeferred() =>
        Assert.Equal(TimeSpan.FromSeconds(90), TallyCallProtection.Defer(Now.AddSeconds(90), Now));

    [Fact]
    public void PastTheStuckLimit_RestartAllowed() => Assert.Null(TallyCallProtection.Defer(Now.AddSeconds(-1), Now));

    [Fact]
    public void BogusFarFuture_IsIgnored() => Assert.Null(TallyCallProtection.Defer(Now.AddHours(2), Now));
}
