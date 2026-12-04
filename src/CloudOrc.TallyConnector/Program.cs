using CloudOrc.TallyConnector;
using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.Detection;
using CloudOrc.TallyConnector.Documents;
using CloudOrc.TallyConnector.Outbox;
using CloudOrc.TallyConnector.Registration;
using CloudOrc.TallyConnector.State;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Options;
using Serilog;

if (args.Length > 0 && args[0] is "--version" or "-v")
{
    Console.WriteLine("CloudOrc Tally Connector");
    Console.WriteLine($"Version: {ConnectorVersion.Current}");
    return 0;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args.Where(a => !a.Equals("--activate", StringComparison.OrdinalIgnoreCase)).ToArray(),
    ContentRootPath = AppContext.BaseDirectory,
});

// Optional machine-local overrides in the state folder (written by an installer / admin).
var bootstrap = builder.Configuration.GetSection(TallyConnectorOptions.SectionName).Get<TallyConnectorOptions>() ?? new TallyConnectorOptions();
builder.Configuration.AddJsonFile(TallyConnectorOptions.SettingsFileFor(bootstrap.ResolvedStateDirectory), optional: true, reloadOnChange: false);
builder.Configuration.AddCommandLine(args.Where(a => !a.Equals("--activate", StringComparison.OrdinalIgnoreCase)).ToArray());
var connectorOptions = builder.Configuration.GetSection(TallyConnectorOptions.SectionName).Get<TallyConnectorOptions>() ?? new TallyConnectorOptions();

Directory.CreateDirectory(connectorOptions.LogsDirectory);
builder.Logging.ClearProviders();
builder.Services.AddSerilog((services, lc) => lc
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(connectorOptions.LogsDirectory, "tallyconnector-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"));

builder.Services.Configure<TallyConnectorOptions>(builder.Configuration.GetSection(TallyConnectorOptions.SectionName));
builder.Services.AddWindowsService(o => o.ServiceName = "CloudOrcTallyConnector");

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new ConnectorStateDatabase(
    sp.GetRequiredService<IOptions<TallyConnectorOptions>>().Value.DatabasePath,
    sp.GetRequiredService<ILoggerFactory>().CreateLogger<ConnectorStateDatabase>()));
builder.Services.AddSingleton<ConnectorStore>();
builder.Services.AddSingleton<CredentialStore>();
builder.Services.AddSingleton<ConnectorRuntime>();
builder.Services.AddSingleton<ICredentialSource>(sp => sp.GetRequiredService<ConnectorRuntime>());
builder.Services.AddSingleton<ICloudOrcApi, CloudOrcApiClient>();
builder.Services.AddSingleton<ITallyTransport, TallyHttpTransport>();
builder.Services.AddSingleton<ITallyGateway, TallyGateway>();
builder.Services.AddSingleton<PartyLedgerCache>();
builder.Services.AddSingleton<DetectionService>();
builder.Services.AddSingleton<PartySyncService>();
builder.Services.AddSingleton<PdfAttachmentService>();
builder.Services.AddSingleton<ActivationService>();
builder.Services.AddSingleton<OutboxDispatcher>();

// `--activate WATC-XXXX-XXXX`: one-shot registration, then exit (0 = activated). Run as Administrator.
var activateIndex = Array.FindIndex(args, a => a.Equals("--activate", StringComparison.OrdinalIgnoreCase));
if (activateIndex >= 0)
{
    if (activateIndex + 1 >= args.Length)
    {
        Console.Error.WriteLine("Usage: CloudOrc.TallyConnector.exe --activate WATC-XXXX-XXXX");
        return 2;
    }

    connectorOptions.ValidatedApiBase();
    using var cliHost = builder.Build();
    var outcome = await cliHost.Services.GetRequiredService<ActivationService>().ActivateAsync(args[activateIndex + 1], CancellationToken.None);
    Console.WriteLine(outcome == ActivationOutcome.Activated
        ? "Activated. Start (or restart) the CloudOrcTallyConnector service."
        : $"Activation failed: {outcome}. See the log in {connectorOptions.LogsDirectory}.");
    await Log.CloseAndFlushAsync();
    return outcome switch
    {
        ActivationOutcome.Activated => 0,
        ActivationOutcome.InvalidCode => 2,
        ActivationOutcome.Rejected => 3,
        _ => 4,
    };
}

connectorOptions.ValidatedApiBase(); // fail fast on a missing / insecure API URL
builder.Services.AddHostedService<ConnectorWorker>();
builder.Services.AddHostedService<OutboxDispatcherService>();

var host = builder.Build();
await host.RunAsync();
return 0;
