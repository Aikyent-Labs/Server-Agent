using CloudOrc.WorkspaceUI.Services;
using Xunit;

namespace CloudOrc.WorkspaceUI.Tests;

/// <summary>Launcher (left) vs desktop (right) is decided from the TSPlus seat setting before the panel shows.</summary>
public sealed class FloatingPanelSeatTests
{
    private static readonly string[] Ini =
    [
        "[App1]",
        "appname=FloatingPanel",
        @"path=""C:\Program Files (x86)\TSplus\UserDesktop\files\FloatingPanel.exe""",
        "users=SERVER\\cevious007;sayjaan2",
        "groups=FP-Users",
        "[App2]",
        "appname=Microsoft Remote Desktop",
        @"path=C:\Windows\System32\mstsc.exe",
        "users=deskuser;cevious007",
        "[App3]",
        "appname=Tally",
        @"path=C:\Tally\tally.exe",
        "users=deskuser",
    ];

    [Theory]
    [InlineData("cevious007", true)]  // on both Floating Panel and Remote Desktop: Floating Panel wins (as the backend)
    [InlineData("SAYJAAN2", true)]    // case does not matter
    [InlineData("deskuser", false)]   // full desktop seat
    [InlineData("nobody", false)]
    public void Floating_panel_users_are_launcher_sessions(string user, bool floating)
    {
        Assert.Equal(floating, TsplusAppSource.IsFloatingPanelSeat(Ini, user, []));
    }

    [Fact]
    public void Group_membership_and_all_users_count()
    {
        Assert.True(TsplusAppSource.IsFloatingPanelSeat(Ini, "ravi", ["FP-Users"]));
        string[] all = ["[App1]", "appname=Floating Panel", @"path=C:\TSplus\FloatingPanel.exe", "all_users=yes"];
        Assert.True(TsplusAppSource.IsFloatingPanelSeat(all, "anyone", []));
    }

    private static readonly string[] FolderIni =
    [
        "[App1]", "appname=FloatingPanel", @"path=""C:\Program Files (x86)\TSplus\UserDesktop\CloudeFloatingPanel.exe""", "users=ravi",
        "[App2]", "appname=Tally", @"path=C:\Tally\tally.exe", "users=ravi",
        // six folders, all through the same launcher, told apart only by their start folder / argument
        "[App3]", "appname=Export", @"path=C:\Program Files (x86)\TSplus\UserDesktop\files\folder.exe", @"startup=D:\WS\CloudDrive\Export", "users=ravi",
        "[App4]", "appname=TallyData", @"path=C:\Program Files (x86)\TSplus\UserDesktop\files\folder.exe", @"startup=D:\WS\CloudDrive\TallyData", "users=ravi",
        "[App5]", "appname=Backup", @"path=C:\Program Files (x86)\TSplus\UserDesktop\files\folder.exe", @"startup=D:\WS\CloudDrive\Backup", "users=ravi",
        "[App6]", "appname=Reports", @"path=C:\Program Files (x86)\TSplus\UserDesktop\files\folder.exe", @"startup=D:\WS\CloudDrive\Reports", "users=ravi",
        "[App7]", "appname=GST", @"path=C:\Program Files (x86)\TSplus\UserDesktop\files\folder.exe", @"appcmdline=D:\WS\CloudDrive\GST", "users=ravi",
        "[App8]", "appname=Scans", @"path=C:\Program Files (x86)\TSplus\UserDesktop\files\folder.exe", @"cmdline=D:\WS\CloudDrive\Scans", "users=ravi",
    ];

    [Fact]
    public void Every_TSPlus_folder_shows_up_like_in_the_TSPlus_panel()
    {
        var apps = TsplusAppSource.ForUser(FolderIni, "ravi", []);
        Assert.Equal(["Tally", "Export", "TallyData", "Backup", "Reports", "GST", "Scans"], apps.Select(a => a.Name));
        Assert.Equal(6, apps.Count(a => a.IsFolder));
        Assert.Equal(@"D:\WS\CloudDrive\GST", apps.Single(a => a.Name == "GST").Arguments); // read from appcmdline
    }

    [Fact]
    public void The_floating_panel_program_is_taken_from_the_TSPlus_configuration()
    {
        Assert.Equal(["CloudeFloatingPanel"], TsplusAppSource.FloatingPanelProcessNames(FolderIni));
        Assert.Equal(["FloatingPanel"], TsplusAppSource.FloatingPanelProcessNames(Ini));
        string[] shell = ["[App1]", "appname=Floating Panel", @"path=C:\Windows\explorer.exe", "all_users=yes"];
        Assert.Empty(TsplusAppSource.FloatingPanelProcessNames(shell)); // never a shell
    }

    [Fact]
    public void Group_membership_is_also_read_live_not_only_from_the_logon_snapshot()
    {
        // Every local account is in at least one local group (Users / Administrators).
        Assert.NotEmpty(TsplusAppSource.LiveLocalGroups(System.Environment.UserName));
        Assert.Empty(TsplusAppSource.LiveLocalGroups("no-such-user-" + System.Guid.NewGuid().ToString("N")[..8]));
    }

    [Fact]
    public void Entries_left_out_are_explained_for_the_log()
    {
        string[] ini =
        [
            "[App1]", "appname=Reports", @"path=C:\TSplusilesolder.exe", @"cmdline=D:\WS\Reports", @"groups=SRV\seat_access_9", "users=",
            "[App2]", "appname=Export", @"path=C:\TSplusilesolder.exe", @"cmdline=D:\WS\Export", "users=ravi",
            "[App3]", "appname=Export", @"path=C:\TSplusilesolder.exe", @"cmdline=D:\WS\Export", "users=ravi",
        ];
        var apps = TsplusAppSource.ForUser(ini, "ravi", [], out var skipped);
        Assert.Single(apps);
        Assert.Contains(skipped, s => s.StartsWith("Reports (not assigned") && s.Contains("seat_access_9"));
        Assert.Contains("Export (duplicate)", skipped);
        // the same seat once its access group is known (e.g. read live) gets the folder
        Assert.Equal(2, TsplusAppSource.ForUser(ini, "ravi", ["seat_access_9"]).Count);
    }
}
