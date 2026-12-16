using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.Provisioning;
using CloudOrc.ControlAgent.Provisioning.Steps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tests.Provisioning;

public sealed class ProvisioningRegistrationTests
{
    [Fact]
    public void Everything_the_engine_needs_resolves_from_the_container()
    {
        using var dir = new TempDir();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOptions<ControlAgentOptions>>(Options.Create(new ControlAgentOptions { DataDirectory = dir.Path }));
        ProvisioningRegistration.Add(services, new ProvisioningOptions(), new ControlAgentOptions { DataDirectory = dir.Path });
        services.AddSingleton<IProvisioningEventSink, RecordingSink>(); // the real one needs the backend outbox

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var handlers = provider.GetServices<ITypedCommandHandler>().Select(h => h.CommandType).ToList();
        Assert.Equal(7, handlers.Count);
        Assert.All(handlers, t => Assert.True(ProvisioningCommandTypes.IsProvisioning(t)));

        var registry = provider.GetRequiredService<StepExecutorRegistry>();
        foreach (var kind in new[]
                 {
                     ProvisioningStepKinds.FolderEnsure, ProvisioningStepKinds.AclGrant, ProvisioningStepKinds.UserEnsure,
                     ProvisioningStepKinds.GroupEnsure, ProvisioningStepKinds.GroupAddMember, ProvisioningStepKinds.InstallerCache,
                     ProvisioningStepKinds.DiskCheck, ProvisioningStepKinds.PowerShell
                 })
        {
            Assert.NotNull(registry.Find(kind));
        }

        var engine = provider.GetRequiredService<ProvisioningEngine>();
        Assert.Same(engine, provider.GetServices<IHostedService>().OfType<ProvisioningEngine>().Single());
        Assert.StartsWith(Path.Combine(dir.Path, "provisioning"), engine.HeartbeatFilePath);
        Assert.False(provider.GetRequiredService<ProvisioningStore>().InMemory);
        provider.GetRequiredService<IScriptRunner>().Dispose();
    }
}
