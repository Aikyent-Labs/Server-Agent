using CloudOrc.Agent.Contracts.Workspace;
using CloudOrc.WorkspaceUI.Services;
using CloudOrc.WorkspaceUI.Ui;

namespace CloudOrc.WorkspaceUI.Tests;

/// <summary>"CloudOrc panel restored" popup: when the panel counts as recovered, and how alerts look.</summary>
public class AlertPopupTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private static WorkspaceSessionState Prev(string state = WorkspaceSessionState.StateRunning, string user = "rw-user", int pid = 100, double secondsAgo = 30) => new()
    {
        SessionId = 3, ProcessId = pid, Username = user, State = state, HeartbeatAt = Now.AddSeconds(-secondsAgo), StartedAt = Now.AddHours(-1)
    };

    [Fact]
    public void Previous_panel_died_while_running_is_a_recovery() =>
        Assert.True(PanelRecovery.WasRecovered(Prev(), "RW-USER", 200, Now, _ => false));

    [Fact]
    public void Previous_panel_still_alive_is_not_a_recovery() =>
        Assert.False(PanelRecovery.WasRecovered(Prev(), "rw-user", 200, Now, _ => true));

    [Theory]
    [InlineData(WorkspaceSessionState.StateUserExit)]
    [InlineData(WorkspaceSessionState.StateDisabled)]
    [InlineData(WorkspaceSessionState.StateFallback)]
    public void Panel_closed_on_purpose_is_not_a_recovery(string state) =>
        Assert.False(PanelRecovery.WasRecovered(Prev(state), "rw-user", 200, Now, _ => false));

    [Fact]
    public void Old_heartbeat_means_a_new_sign_in_not_a_recovery() =>
        Assert.False(PanelRecovery.WasRecovered(Prev(secondsAgo: 3600), "rw-user", 200, Now, _ => false));

    [Fact]
    public void Another_users_state_file_or_no_file_is_not_a_recovery()
    {
        Assert.False(PanelRecovery.WasRecovered(Prev(user: "someone-else"), "rw-user", 200, Now, _ => false));
        Assert.False(PanelRecovery.WasRecovered(null, "rw-user", 200, Now, _ => false));
        Assert.False(PanelRecovery.WasRecovered(Prev(pid: 200), "rw-user", 200, Now, _ => false));
    }

    [Fact]
    public void Panel_restored_alert_is_green_and_says_running_normally()
    {
        var look = NotificationLook.For(new AlertItem { Severity = "success", Type = AlertTypes.PanelRestored });
        Assert.Equal("#16A34A", look.Strong);
        Assert.Equal("Running normally", look.PillText);
    }

    [Theory]
    [InlineData("critical", "Action needed", 20)]
    [InlineData("warning", "Needs a look", 12)]
    [InlineData("info", "New alert", 10)]
    public void Severity_sets_the_pill_and_how_long_the_popup_stays(string severity, string pill, int seconds)
    {
        var look = NotificationLook.For(new AlertItem { Severity = severity });
        Assert.Equal(pill, look.PillText);
        Assert.Equal(seconds, look.Seconds);
    }
}
