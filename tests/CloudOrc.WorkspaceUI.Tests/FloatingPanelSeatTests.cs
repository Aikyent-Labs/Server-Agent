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
}
