using System.Runtime.Versioning;
using CloudOrc.Agent.Contracts.Identity;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.DurableQueue;
using CloudOrc.ControlAgent.Provisioning.Steps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CloudOrc.ControlAgent.Provisioning;

/// <summary>DI wiring of the Provisioning Engine (server profile, Windows, backend connection enabled).</summary>
[SupportedOSPlatform("windows")]
public static class ProvisioningRegistration
{
    public static string DataDirectory(ProvisioningOptions options, ControlAgentOptions controlOptions) =>
        options.DataDirectoryOverride ?? Path.Combine(controlOptions.DataDirectory, "provisioning");

    public static void Add(IServiceCollection services, ProvisioningOptions options, ControlAgentOptions controlOptions)
    {
        var dataDirectory = DataDirectory(options, controlOptions);

        services.AddSingleton(options);
        services.AddSingleton<ISpecProtector, DpapiSpecProtector>();
        services.AddSingleton(sp => new ProvisioningStore(
            Path.Combine(dataDirectory, "provisioning.db"),
            sp.GetRequiredService<ISpecProtector>(),
            sp.GetRequiredService<ILogger<ProvisioningStore>>()));
        services.AddSingleton<ResourceLocks>();
        services.AddSingleton<IServerPressure, WatchdogServerPressure>();
        services.AddSingleton<IScriptRunner>(sp => new RunspacePoolScriptRunner(options.RunspacePoolSize, sp.GetRequiredService<ILogger<RunspacePoolScriptRunner>>()));
        services.AddSingleton<ILocalAccounts, NetApiLocalAccounts>();

        services.AddSingleton<IStepExecutor, FolderEnsureStep>();
        services.AddSingleton<IStepExecutor, AclGrantStep>();
        services.AddSingleton<IStepExecutor, UserEnsureStep>();
        services.AddSingleton<IStepExecutor, GroupEnsureStep>();
        services.AddSingleton<IStepExecutor, GroupAddMemberStep>();
        services.AddSingleton<IStepExecutor, InstallerCacheStep>();
        services.AddSingleton<IStepExecutor, DiskCheckStep>();
        services.AddSingleton<IStepExecutor, PowerShellStep>();
        services.AddSingleton(sp => new StepExecutorRegistry(sp.GetServices<IStepExecutor>()));

        services.AddSingleton<IProvisioningEventSink>(sp => new OutboxProvisioningEventSink(
            sp.GetRequiredService<OutboxStore>(),
            sp.GetRequiredService<OutboxDispatcherService>(),
            sp.GetRequiredService<TimeProvider>()));

        services.AddSingleton(sp => new ProvisioningEngine(
            sp.GetRequiredService<ProvisioningStore>(),
            sp.GetRequiredService<StepExecutorRegistry>(),
            sp.GetRequiredService<IProvisioningEventSink>(),
            sp.GetRequiredService<IServerPressure>(),
            sp.GetRequiredService<ResourceLocks>(),
            options,
            dataDirectory,
            sp.GetService<AgentIdentity>()?.AgentId,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ProvisioningEngine>>()));
        services.AddHostedService(sp => sp.GetRequiredService<ProvisioningEngine>());

        services.AddSingleton<ITypedCommandHandler, ProvisionJobSubmitHandler>();
        services.AddSingleton<ITypedCommandHandler, ProvisionJobStatusHandler>();
        services.AddSingleton<ITypedCommandHandler, ProvisionJobCancelHandler>();
        services.AddSingleton<ITypedCommandHandler, ProvisionJobRetryHandler>();
        services.AddSingleton<ITypedCommandHandler, ProvisionEngineStatusHandler>();
        services.AddSingleton<ITypedCommandHandler, ProvisionEngineDrainHandler>();
        services.AddSingleton<ITypedCommandHandler, ProvisionEngineResumeHandler>();
    }
}
