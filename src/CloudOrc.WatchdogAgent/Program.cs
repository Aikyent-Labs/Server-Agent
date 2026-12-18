using CloudOrc.Agent.Contracts.Versioning;
using CloudOrc.WatchdogAgent.Configuration;
using CloudOrc.WatchdogAgent.ControlAgentManagement;
using CloudOrc.WatchdogAgent.Recovery;
using CloudOrc.WatchdogAgent.Services;
using Serilog;

// Same "--version"/"-v" convention as CloudOrc.ControlAgent.exe (see its Program.cs) - kept
// consistent so any script/operator that checks the Control Agent's version can check the
// Watchdog's the same way. Not itself required by the installer, which only shells out to
// the Control Agent's CLI.
if (args.Length > 0 && (string.Equals(args[0], "--version", StringComparison.OrdinalIgnoreCase) || string.Equals(args[0], "-v", StringComparison.OrdinalIgnoreCase)))
{
    Console.WriteLine("CloudOrc WatchdogAgent");
    Console.WriteLine($"Version: {AgentVersionInfo.GetVersion()}");
    return 0;
}

var builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<WatchdogOptions>(builder.Configuration.GetSection(WatchdogOptions.SectionName));

var watchdogOptions =
    builder.Configuration.GetSection(WatchdogOptions.SectionName).Get<WatchdogOptions>()
    ?? new WatchdogOptions();

Directory.CreateDirectory(watchdogOptions.DataDirectory);
Directory.CreateDirectory(watchdogOptions.LogsDirectory);

builder.Logging.ClearProviders();
builder.Services.AddSerilog((services, loggerConfiguration) => loggerConfiguration
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(watchdogOptions.LogsDirectory, "watchdogagent-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"));

// Runs as a normal console app under `dotnet run`; automatically switches to Windows
// Service lifetime when launched by the Service Control Manager. See
// docs/WINDOWS_SERVICE_INSTALLATION.md for how to install it as CloudOrcWatchdogAgent.
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "CloudOrcWatchdogAgent";
});

builder.Services.AddSingleton(watchdogOptions);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ControlAgentServiceManager>();
builder.Services.AddSingleton<ControlAgentHealthClient>();
builder.Services.AddSingleton<WatchdogResourceMonitors>();
builder.Services.AddSingleton<AgentMetricsFile>();
builder.Services.AddSingleton<ConsecutiveFailureTracker>();
builder.Services.AddSingleton<RecoveryRateLimiter>();

// Provisioning Engine support: engine heartbeat check (part of the health check), restart history,
// and the server snapshot the engine uses to size its slots. Plain Windows APIs only, never PowerShell.
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.Provisioning.EngineHeartbeatProbe>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.Provisioning.RecoveryHistoryFile>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.Provisioning.ServerSnapshotCollector>();
builder.Services.AddHostedService<CloudOrc.WatchdogAgent.Provisioning.ServerSnapshotWriter>();

builder.Services.AddHostedService<WatchdogMonitorService>();

// Jobs feed for the admin Jobs page (docs/watchdog-jobs-feed.md): heartbeat, relay of undelivered provisioning
// events, hung-job reports, read-only diagnose checks. Additive; an old backend (404) only makes it back off.
builder.Services.Configure<CloudOrc.WatchdogAgent.JobsFeed.JobsFeedOptions>(
    builder.Configuration.GetSection(CloudOrc.WatchdogAgent.JobsFeed.JobsFeedOptions.SectionName));
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.IAgentLinkSource, CloudOrc.WatchdogAgent.JobsFeed.EnrollmentAgentLinkSource>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.IJobsFeedTransport, CloudOrc.WatchdogAgent.JobsFeed.JobsFeedClient>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.IControlAgentJobSource, CloudOrc.WatchdogAgent.JobsFeed.ControlAgentStateReader>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.IAgentStatusSource, CloudOrc.WatchdogAgent.JobsFeed.AgentStatusCollector>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.IDiagnoseCheck, CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.ServiceCheck>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.IDiagnoseCheck, CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.DiskCheck>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.IDiagnoseCheck, CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.LocalUserCheck>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.IDiagnoseCheck, CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.LocalGroupCheck>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.IDiagnoseCheck>(_ => new CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.PathAccessCheck());
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.IDiagnoseCheck, CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.FileCheck>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.IDiagnoseCheck, CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.EventLogCheck>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.IDiagnoseCheck, CloudOrc.WatchdogAgent.JobsFeed.Diagnostics.ProcessCheck>();
builder.Services.AddHostedService<CloudOrc.WatchdogAgent.JobsFeed.JobsFeedService>();

// Remote Workspace panel supervision (handoff v1.2 Â§31, Â§48). Idle when the panel is not installed.
builder.Services.Configure<CloudOrc.WatchdogAgent.Workspace.WorkspaceUiOptions>(
    builder.Configuration.GetSection(CloudOrc.WatchdogAgent.Workspace.WorkspaceUiOptions.SectionName));
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.Workspace.ISessionHost, CloudOrc.WatchdogAgent.Workspace.WindowsSessionHost>();
builder.Services.AddSingleton<CloudOrc.WatchdogAgent.Workspace.LastKnownGoodStore>();
builder.Services.AddHostedService<CloudOrc.WatchdogAgent.Workspace.WorkspaceUiSupervisor>();

var host = builder.Build();

try
{
    Log.Information(
        "CloudOrc Watchdog Agent starting. Monitoring service '{ServiceName}'.",
        watchdogOptions.ControlAgentServiceName);
    host.Run();
}
finally
{
    Log.CloseAndFlush();
}

return 0;
