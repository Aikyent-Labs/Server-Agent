using Xunit;

namespace CloudOrc.Agent.Tray.Tests;

public class ShowSignalTests
{
    [Fact]
    public void A_second_start_signals_the_running_icon()
    {
        var name = @"Local\CloudOrc.Test." + Guid.NewGuid().ToString("N");
        Assert.False(ShowSignal.Notify(name));

        using var signal = ShowSignal.TryCreate(name);
        Assert.NotNull(signal);
        Assert.False(signal!.WaitOne(0));
        Assert.True(ShowSignal.Notify(name));
        Assert.True(signal.WaitOne(1000));
    }
}
