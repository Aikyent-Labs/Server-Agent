using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.Detection;
using CloudOrc.TallyConnector.Documents;
using CloudOrc.TallyConnector.Outbox;
using CloudOrc.TallyConnector.Registration;
using CloudOrc.TallyConnector.State;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector;

/// <summary>
/// The connector's services in one place. Used by the standalone connector exe (Program.cs, customer's own computer)
/// AND by the CloudOrc Server Agent, which runs one connector per hosted subscription in its own process (these
/// source files are linked into the agent - same code, no second copy).
/// </summary>
public static class ConnectorServices
{
    /// <summary>Everything but the two background loops. Needs IOptions&lt;TallyConnectorOptions&gt; and logging.</summary>
    public static IServiceCollection AddTallyConnectorCore(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => new ConnectorStateDatabase(
            sp.GetRequiredService<IOptions<TallyConnectorOptions>>().Value.DatabasePath,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<ConnectorStateDatabase>()));
        services.AddSingleton<ConnectorStore>();
        services.AddSingleton<CredentialStore>();
        services.AddSingleton<ConnectorRuntime>();
        services.AddSingleton<ICredentialSource>(sp => sp.GetRequiredService<ConnectorRuntime>());
        services.AddSingleton<ICloudOrcApi, CloudOrcApiClient>();
        services.AddSingleton<TallyEndpoint>();
        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<ITallyHostProbe, WindowsTallyHostProbe>();
            services.AddSingleton<TallyPortDiscovery>();
        }

        services.AddSingleton<ITallyTransport, TallyHttpTransport>();
        services.AddSingleton<ITallyGateway, TallyGateway>();
        services.AddSingleton<PartyLedgerCache>();
        services.AddSingleton<DetectionService>();
        services.AddSingleton<PartySyncService>();
        services.AddSingleton<DocRecordsService>();
        services.AddSingleton<ITallyInvoicePrinter, TallyInvoicePrinter>();
        services.AddSingleton<PdfAttachmentService>();
        services.AddSingleton<ActivationService>();
        services.AddSingleton<OutboxDispatcher>();
        return services;
    }

    /// <summary>The poll loop (activation, heartbeat, detection) and the event sender.</summary>
    public static IServiceCollection AddTallyConnectorWorkers(this IServiceCollection services)
    {
        services.AddHostedService<ConnectorWorker>();
        services.AddHostedService<OutboxDispatcherService>();
        return services;
    }
}
