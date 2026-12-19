using CloudOrc.Agent.Tray.Protocol;

namespace CloudOrc.Agent.Tray.Tests;

/// <summary>Tally Agent token in the tray (Aiky Fusion §12): token entry, server "Link Tally", status line.</summary>
public sealed class TrayTallyTests
{
    private static LocalStatusResponse Connected(string? mode, bool? linked = null, string? message = null) => new()
    {
        State = LocalAgentStates.Connected,
        DeviceName = "SRV-1",
        AgentVersion = "1.7.0",
        DiagnosticsId = "d1",
        TallyMode = mode,
        TallyLinked = linked,
        TallyMessage = message
    };

    [Fact]
    public void A_token_is_recognised_whatever_its_case_and_codes_are_not()
    {
        Assert.True(TrayViewModel.LooksLikeTallyToken(" CLT1.eyJ2Ijox.abcdef12 "));
        Assert.True(TrayViewModel.LooksLikeTallyToken("clt1.x.y"));
        Assert.False(TrayViewModel.LooksLikeTallyToken("ABCD-1234"));
    }

    [Fact]
    public void A_server_without_a_linked_token_offers_Link_Tally()
    {
        var model = TrayViewModel.FromResponse(Connected("server", false, "Tally is not linked yet."));
        Assert.Equal(TrayScreen.Connected, model.Screen);
        Assert.True(model.ShowLinkTally);
        Assert.Equal("Tally is not linked yet.", model.TallyText);

        var entry = TrayViewModel.FromResponse(Connected("server", false), linkTallyRequested: true);
        Assert.Equal(TrayScreen.NotActivated, entry.Screen);
        Assert.True(entry.IsTallyLinkEntry);
    }

    [Fact]
    public void A_linked_server_and_a_Tally_PC_show_their_status_without_the_button()
    {
        var server = TrayViewModel.FromResponse(Connected("server", true, "Tally linked to CloudOrc (SRV-1)"), linkTallyRequested: true);
        Assert.Equal(TrayScreen.Connected, server.Screen);
        Assert.False(server.ShowLinkTally);
        Assert.Equal("Tally linked to CloudOrc (SRV-1)", server.TallyText);

        var pc = TrayViewModel.FromResponse(Connected("local"));
        Assert.False(pc.ShowLinkTally);
        Assert.Equal("CloudOrc Tally Agent - this PC", pc.TallyText);

        Assert.Null(TrayViewModel.FromResponse(Connected(null)).TallyText);
    }
}
