using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.ControlAgent.Backup;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.Tally;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tests.Startup;

/// <summary>CloudOrc Tally Agent (profile TallyLocal) on a customer PC: locked to the Tally gateway.</summary>
public sealed class AgentProfilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "co-profile-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("TallyLocal", "TallyLocal")]
    [InlineData(" tallylocal ", "TallyLocal")]
    [InlineData("server", "Server")]
    [InlineData("Backup", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Normalize_AcceptsOnlyKnownProfiles(string? input, string? expected) =>
        Assert.Equal(expected, AgentProfiles.Normalize(input));

    [Fact]
    public void SetProfile_WritesFile_GetProfileReadsIt_DefaultIsServer()
    {
        Assert.Null(AgentProfiles.TryRead(_dir));
        Assert.Equal(0, AgentProfiles.RunCommandLine(["set-profile", "tallylocal"], _dir));
        Assert.Equal(AgentProfiles.TallyLocal, AgentProfiles.TryRead(_dir));
        Assert.Equal(2, AgentProfiles.RunCommandLine(["set-profile", "nonsense"], _dir));
        Assert.Equal(2, AgentProfiles.RunCommandLine(["set-profile"], _dir));
        Assert.Equal(AgentProfiles.TallyLocal, AgentProfiles.TryRead(_dir)); // a bad call never overwrites
    }

    [Fact]
    public void TryRead_CorruptFile_IsNull()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(AgentProfiles.PathFor(_dir), "{ not json");
        Assert.Null(AgentProfiles.TryRead(_dir));
    }

    [Fact]
    public void TallyLocal_Overrides_BeatAppsettings_AndLockServerFeaturesOff()
    {
        AgentProfiles.Write(_dir, AgentProfiles.TallyLocal);
        // appsettings that (wrongly) switches everything on.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ControlAgent:PowerShellExecEnabled"] = "true",
                ["ControlAgent:LocalFileModeEnabled"] = "true",
                ["Backup:Enabled"] = "true",
                ["Sync:Enabled"] = "true",
                ["Tally:Enabled"] = "true",
                ["TallyGateway:Enabled"] = "false",
                ["TallyGateway:CpuSoftLimitPercent"] = "95",
            })
            .AddJsonFile(AgentProfiles.PathFor(_dir), optional: true)
            .Build();
        Assert.True(AgentProfiles.IsTallyLocal(config[AgentProfiles.ConfigKey]));
        var locked = new ConfigurationBuilder().AddConfiguration(config).AddInMemoryCollection(AgentProfiles.TallyLocalOverrides()).Build();

        var agent = locked.GetSection(ControlAgentOptions.SectionName).Get<ControlAgentOptions>()!;
        Assert.Equal(AgentProfiles.TallyLocal, agent.Profile);
        Assert.False(agent.PowerShellExecEnabled);
        Assert.False(agent.LocalFileModeEnabled);
        Assert.False(locked.GetSection(BackupOptions.SectionName).Get<BackupOptions>()!.Enabled);
        Assert.False(locked.GetSection(CloudOrc.ControlAgent.Sync.SyncOptions.SectionName).Get<CloudOrc.ControlAgent.Sync.SyncOptions>()!.Enabled);
        Assert.False(locked.GetSection(TallyOptions.SectionName).Get<TallyOptions>()!.Enabled);
        var gateway = locked.GetSection(TallyGatewayOptions.SectionName).Get<TallyGatewayOptions>()!;
        Assert.True(gateway.Enabled);
        Assert.True(gateway.InventoryEnabled);
        Assert.Equal(70, gateway.CpuSoftLimitPercent);
        Assert.Equal(85, gateway.CpuHardLimitPercent);
    }

    [Fact]
    public void ServerProfile_IsTheDefault_NoOverrides()
    {
        var config = new ConfigurationBuilder().AddJsonFile(AgentProfiles.PathFor(_dir), optional: true).Build();
        Assert.False(AgentProfiles.IsTallyLocal(config[AgentProfiles.ConfigKey]));
        Assert.Equal(AgentProfiles.Server, new ControlAgentOptions().Profile);
    }

    [Fact]
    public void TallyLocal_AdvertisesOnlyTallyAndCore_NoServerCapabilities()
    {
        var control = new ControlAgentOptions { DataDirectory = _dir, Profile = AgentProfiles.TallyLocal };
        var paths = new BackupPaths(Options.Create(control), Options.Create(new BackupOptions { Enabled = false }));
        var caps = new AgentCapabilitiesProvider(
            Options.Create(new BackupOptions { Enabled = false }), paths,
            Options.Create(new CloudOrc.ControlAgent.Sync.SyncOptions { Enabled = false }),
            Options.Create(new TallyOptions { Enabled = false }),
            Options.Create(new TallyGatewayOptions { Enabled = true, InventoryEnabled = true }),
            Options.Create(control)).Capabilities;

        Assert.Contains(AgentCapabilities.TallyLocalProfileV1, caps);
        Assert.Contains(Agent.Contracts.Tally.TallyCapabilities.HttpPostV1, caps);
        Assert.Contains(Agent.Contracts.Tally.TallyCapabilities.InventoryV1, caps);
        Assert.Contains(AgentCapabilities.ActivationCodeV1, caps);
        foreach (var serverOnly in new[]
                 {
                     AgentCapabilities.WorkspaceUiV1, AgentCapabilities.WorkspaceFallbackV1, AgentCapabilities.BackupAgentInstallV1,
                     AgentCapabilities.BackupDelegatedV1, AgentCapabilities.DiscoveryV1, AgentCapabilities.BackupV1,
                     Agent.Contracts.FileTransfer.FileTransferCapabilities.FetchV1, Agent.Contracts.Tally.TallyCapabilities.HostedV1
                 })
        {
            Assert.DoesNotContain(serverOnly, caps);
        }
    }

    [Fact]
    public void ServerProfile_StillAdvertisesWorkspace_AndNotTheTallyLocalMarker()
    {
        var control = new ControlAgentOptions { DataDirectory = _dir };
        var paths = new BackupPaths(Options.Create(control), Options.Create(new BackupOptions { Enabled = false }));
        var caps = new AgentCapabilitiesProvider(Options.Create(new BackupOptions { Enabled = false }), paths,
            controlAgentOptions: Options.Create(control)).Capabilities;
        Assert.Contains(AgentCapabilities.WorkspaceUiV1, caps);
        Assert.DoesNotContain(AgentCapabilities.TallyLocalProfileV1, caps);
    }
}
