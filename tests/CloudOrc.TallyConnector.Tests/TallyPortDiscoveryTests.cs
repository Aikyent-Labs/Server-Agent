using CloudOrc.TallyConnector.Tally;
using Xunit;

namespace CloudOrc.TallyConnector.Tests;

public sealed class TallyPortDiscoveryTests
{
    private static readonly HashSet<string> Sayjaan = ["sayjaan34"];

    [Fact]
    public void Finds_the_port_of_the_customers_own_tally_among_other_users()
    {
        var processes = new[] { new TallyProcessInfo(100, "otheruser"), new TallyProcessInfo(200, "SAYJAAN34") };
        var listeners = new Dictionary<int, int> { [9000] = 100, [9101] = 200, [445] = 4 };

        var d = TallyPortDiscovery.Resolve(Sayjaan, processes, listeners, 9000);

        Assert.Equal(9101, d.Port);
        Assert.Null(d.Issue);
        Assert.Equal("sayjaan34", d.User);
    }

    [Fact]
    public void Prefers_the_configured_port_when_tally_listens_on_several()
    {
        var d = TallyPortDiscovery.Resolve(Sayjaan, [new TallyProcessInfo(7, "sayjaan34")], new Dictionary<int, int> { [9000] = 7, [9105] = 7 }, 9105);
        Assert.Equal(9105, d.Port);
    }

    [Fact]
    public void Not_open_when_only_other_users_run_tally()
    {
        var d = TallyPortDiscovery.Resolve(Sayjaan, [new TallyProcessInfo(1, "abc")], new Dictionary<int, int> { [9000] = 1 }, 9000);
        Assert.Null(d.Port);
        Assert.Equal(TallyIssues.NotOpen, d.Issue);
    }

    [Fact]
    public void Port_used_by_other_user_when_own_tally_has_no_port_and_another_tally_holds_it()
    {
        var processes = new[] { new TallyProcessInfo(1, "abc"), new TallyProcessInfo(2, "sayjaan34") };
        var d = TallyPortDiscovery.Resolve(Sayjaan, processes, new Dictionary<int, int> { [9000] = 1 }, 9000);
        Assert.Equal(TallyIssues.PortUsedByOther, d.Issue);
    }

    [Fact]
    public void Port_off_when_own_tally_listens_nowhere()
    {
        var d = TallyPortDiscovery.Resolve(Sayjaan, [new TallyProcessInfo(2, "sayjaan34")], new Dictionary<int, int>(), 9000);
        Assert.Equal(TallyIssues.PortOff, d.Issue);
    }

    [Theory]
    [InlineData(@"WIN-SRV\SayJaan34", "sayjaan34")]
    [InlineData("sayjaan34@cloudorc.local", "sayjaan34")]
    [InlineData("  Abc ", "abc")]
    public void Normalizes_user_names(string raw, string expected) =>
        Assert.Equal(expected, TallyPortDiscovery.NormalizeUser(raw));

    [Fact]
    public void Parses_user_lists() =>
        Assert.Equal(["a", "b"], TallyPortDiscovery.ParseUsers(" A ; b,a ,, "));

    [Fact]
    public void Windows_probe_reads_this_machine_without_throwing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var probe = new WindowsTallyHostProbe();
        Assert.NotNull(probe.TallyProcesses());
        Assert.Contains(135, probe.ListeningPorts().Keys); // RPC endpoint mapper: proves the port byte order
    }
}
