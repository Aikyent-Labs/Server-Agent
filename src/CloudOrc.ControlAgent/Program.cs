using CloudOrc.Agent.Contracts.Abstractions;
using CloudOrc.Agent.Contracts.Identity;
using CloudOrc.Agent.Contracts.Versioning;
using CloudOrc.ControlAgent.Backend;
using CloudOrc.ControlAgent.Backup;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.DurableQueue;
using CloudOrc.ControlAgent.Enrollment;
using CloudOrc.ControlAgent.Health;
using CloudOrc.ControlAgent.Identity;
using CloudOrc.ControlAgent.LocalStatus;
using CloudOrc.ControlAgent.RdpTransferPolicy;
using CloudOrc.ControlAgent.ResourceGovernor;
using CloudOrc.ControlAgent.Services;
using CloudOrc.ControlAgent.Startup;
using CloudOrc.ControlAgent.Telemetry;
using CloudOrc.ControlAgent.Transport;
using CloudOrc.ControlAgent.Updates;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Serilog;

// `--version`/`-v` is checked first, before anything else (including `enroll`) is parsed -
// it must work even with no appsettings.json present and never touches any state. This is
// what the installer's own --version handling, and any operator/script checking "what did
// the upgrade actually install", relies on. See docs/INSTALLATION.md.
if (args.Length > 0 && (string.Equals(args[0], "--version", StringComparison.OrdinalIgnoreCase) || string.Equals(args[0], "-v", StringComparison.OrdinalIgnoreCase)))
{
    Console.WriteLine("CloudOrc ControlAgent");
    Console.WriteLine($"Version: {AgentVersionInfo.GetVersion()}");
    return 0;
}

// `enroll` is a one-shot CLI mode (used by the installer, or manually for re-enrollment)
// that runs BEFORE the normal Worker Service host is built - it never starts the host,
// never opens the backend connection itself, and exits immediately with a code the caller
// (the installer) checks. See docs/ENROLLMENT.md.
// `tally-connect --token CLT1...` (CloudOrc Tally Agent on a customer PC, installer "On this PC"): the one-shot enroll
// below with the Local PC Tally token. `tally-link --token CLT1...` (CloudOrc server): hands the server token to the
// RUNNING service (Tally/TallyLinkCommandLine.cs).
if (args.Length > 0 && string.Equals(args[0], "tally-link", StringComparison.OrdinalIgnoreCase))
{
    return await CloudOrc.ControlAgent.Tally.TallyLinkCommandLine.RunAsync(args.Skip(1).ToArray()).ConfigureAwait(false);
}

if (args.Length > 0 && string.Equals(args[0], "tally-connect", StringComparison.OrdinalIgnoreCase))
{
    var tallyTokenArg = CloudOrc.ControlAgent.Tally.TallyLinkCommandLine.Argument(args, "--token");
    args = tallyTokenArg is null ? ["enroll"] : ["enroll", "--tally-token", tallyTokenArg];
}

if (args.Length > 0 && string.Equals(args[0], "enroll", StringComparison.OrdinalIgnoreCase))
{
    var enrollConfiguration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .Build();
    enrollConfiguration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
        .AddConfiguration(enrollConfiguration)
        .AddJsonFile(ActivationSettingsFile.PathFor(
            (enrollConfiguration.GetSection(ControlAgentOptions.SectionName).Get<ControlAgentOptions>() ?? new ControlAgentOptions()).DataDirectory), optional: true)
        .Build();

    var enrollControlAgentOptions =
        enrollConfiguration.GetSection(ControlAgentOptions.SectionName).Get<ControlAgentOptions>()
        ?? new ControlAgentOptions();
    var enrollActivationOptions =
        enrollConfiguration.GetSection(ActivationOptions.SectionName).Get<ActivationOptions>()
        ?? new ActivationOptions();

    using var enrollLoggerFactory = LoggerFactory.Create(b => b.AddConsole());
    return await EnrollmentCommandLine.RunAsync(args, enrollControlAgentOptions, enrollActivationOptions, enrollLoggerFactory).ConfigureAwait(false);
}

// `set-activation --api-base https://... [--portal-url https://...]` persists where an
// un-activated device redeems activation codes (CO-DEV-BKP-001 section 4). Written by the
// installer from the portal download; not a secret; https only.
if (args.Length > 0 && string.Equals(args[0], "set-activation", StringComparison.OrdinalIgnoreCase))
{
    var setConfiguration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .Build();
    var setOptions = setConfiguration.GetSection(ControlAgentOptions.SectionName).Get<ControlAgentOptions>() ?? new ControlAgentOptions();
    return ActivationSettingsFile.RunCommandLine(args, setOptions.DataDirectory);
}

// `set-profile Server|TallyLocal` / `get-profile`: written by CloudOrcTallySetup.exe (see AgentProfiles).
if (args.Length > 0 && (string.Equals(args[0], "set-profile", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(args[0], "get-profile", StringComparison.OrdinalIgnoreCase)))
{
    var profileConfiguration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .Build();
    var profileOptions = profileConfiguration.GetSection(ControlAgentOptions.SectionName).Get<ControlAgentOptions>() ?? new ControlAgentOptions();
    return AgentProfiles.RunCommandLine(args, profileOptions.DataDirectory);
}

// `workspace fallback ...`: local fallback switch for a server administrator (CloudOrc panel off /
// Alt+Tab back to Windows / TSPlus panel kept). Works without enrollment or internet.
if (args.Length > 0 && string.Equals(args[0], "workspace", StringComparison.OrdinalIgnoreCase))
{
    return CloudOrc.ControlAgent.Workspace.WorkspaceFallbackCli.Run(args.Skip(1).ToArray());
}

// `restart-service` is a one-shot helper the running service launches (detached) after a local
// activation from the tray, so it comes back up in enrolled mode. It only ever restarts this
// agent's own service - no arbitrary commands.
if (args.Length > 0 && string.Equals(args[0], "restart-service", StringComparison.OrdinalIgnoreCase))
{
    await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
    using var controller = new System.ServiceProcess.ServiceController("CloudOrcControlAgent");
    try
    {
        if (controller.Status is not System.ServiceProcess.ServiceControllerStatus.Stopped)
        {
            controller.Stop();
            controller.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
        }

        controller.Start();
        return 0;
    }
    catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine($"Could not restart CloudOrcControlAgent: {ex.Message}");
        return 1;
    }
}

var builder = Host.CreateApplicationBuilder(args);
{
    var bootstrapOptions = builder.Configuration.GetSection(ControlAgentOptions.SectionName).Get<ControlAgentOptions>() ?? new ControlAgentOptions();
    builder.Configuration.AddJsonFile(ActivationSettingsFile.PathFor(bootstrapOptions.DataDirectory), optional: true, reloadOnChange: false);
    builder.Configuration.AddJsonFile(AgentProfiles.PathFor(bootstrapOptions.DataDirectory), optional: true, reloadOnChange: false);
    // Tally-only agent on a customer PC: forced last, so nothing can switch the server features back on.
    if (AgentProfiles.IsTallyLocal(builder.Configuration[AgentProfiles.ConfigKey]))
    {
        builder.Configuration.AddInMemoryCollection(AgentProfiles.TallyLocalOverrides());
    }
}
var isTallyLocal = AgentProfiles.IsTallyLocal(builder.Configuration[AgentProfiles.ConfigKey]);

builder.Services.Configure<ControlAgentOptions>(builder.Configuration.GetSection(ControlAgentOptions.SectionName));
builder.Services.Configure<AgentIdentityOptions>(builder.Configuration.GetSection(AgentIdentityOptions.SectionName));
builder.Services.Configure<BackupOptions>(builder.Configuration.GetSection(BackupOptions.SectionName));
builder.Services.Configure<ActivationOptions>(builder.Configuration.GetSection(ActivationOptions.SectionName));
builder.Services.Configure<UpdateOptions>(builder.Configuration.GetSection(UpdateOptions.SectionName));
builder.Services.Configure<CloudOrc.ControlAgent.Sync.SyncOptions>(builder.Configuration.GetSection(CloudOrc.ControlAgent.Sync.SyncOptions.SectionName));
builder.Services.Configure<CloudOrc.ControlAgent.FileTransfer.FileFetchOptions>(builder.Configuration.GetSection(CloudOrc.ControlAgent.FileTransfer.FileFetchOptions.SectionName));
builder.Services.Configure<CloudOrc.ControlAgent.Tally.TallyOptions>(builder.Configuration.GetSection(CloudOrc.ControlAgent.Tally.TallyOptions.SectionName));
builder.Services.Configure<CloudOrc.ControlAgent.Tally.TallyGatewayOptions>(builder.Configuration.GetSection(CloudOrc.ControlAgent.Tally.TallyGatewayOptions.SectionName));
var tallyOptions =
    builder.Configuration.GetSection(CloudOrc.ControlAgent.Tally.TallyOptions.SectionName).Get<CloudOrc.ControlAgent.Tally.TallyOptions>()
    ?? new CloudOrc.ControlAgent.Tally.TallyOptions();

var syncOptions =
    builder.Configuration.GetSection(CloudOrc.ControlAgent.Sync.SyncOptions.SectionName).Get<CloudOrc.ControlAgent.Sync.SyncOptions>()
    ?? new CloudOrc.ControlAgent.Sync.SyncOptions();

var backupOptions =
    builder.Configuration.GetSection(BackupOptions.SectionName).Get<BackupOptions>()
    ?? new BackupOptions();

var provisioningOptions =
    builder.Configuration.GetSection(CloudOrc.ControlAgent.Provisioning.ProvisioningOptions.SectionName).Get<CloudOrc.ControlAgent.Provisioning.ProvisioningOptions>()
    ?? new CloudOrc.ControlAgent.Provisioning.ProvisioningOptions();
builder.Services.Configure<CloudOrc.ControlAgent.Provisioning.ProvisioningOptions>(
    builder.Configuration.GetSection(CloudOrc.ControlAgent.Provisioning.ProvisioningOptions.SectionName));

// Two separate products: when the CloudOrc Backup Agent is installed here, backup is its job.
var backupDelegated = backupOptions.Enabled && backupOptions.DeferToBackupAgent && BackupAgentPresence.IsInstalled();
if (backupDelegated)
{
    backupOptions.Enabled = false;
    builder.Services.PostConfigure<BackupOptions>(o => o.Enabled = false);
}

var controlAgentOptions =
    builder.Configuration.GetSection(ControlAgentOptions.SectionName).Get<ControlAgentOptions>()
    ?? new ControlAgentOptions();

var backendOptions =
    builder.Configuration.GetSection(BackendConnectionOptions.SectionName).Get<BackendConnectionOptions>()
    ?? new BackendConnectionOptions();

// Directories must exist before Serilog's file sink (below) tries to write into logs\.
DirectoryBootstrapper.EnsureDirectories(controlAgentOptions);
// Restrict the data directory to SYSTEM + Administrators. Windows re-applies the new DACL to every
// file below it, which takes minutes on a data directory full of files from an older agent - so it
// never blocks startup (the service must report "started" within the SCM timeout): it is skipped
// when already applied and otherwise runs in the background. Local command files stay refused
// until then (LocalFileCommandSource checks the ACL before executing anything).
if (OperatingSystem.IsWindows() && controlAgentOptions.HardenDataDirectoryAcl
    && !DataDirectoryAcl.IsHardened(controlAgentOptions.DataDirectory))
{
    var dataDirectory = controlAgentOptions.DataDirectory;
    _ = Task.Run(() =>
    {
        if (DataDirectoryAcl.Harden(dataDirectory) is { } aclError)
        {
            Console.Error.WriteLine($"WARNING: could not restrict {dataDirectory} to SYSTEM and Administrators: {aclError}");
        }
    });
}

// If this agent has been enrolled, the persisted, backend-issued BackendUrl always wins
// over whatever is (or isn't) in appsettings.json - enrollment, not manual configuration,
// is the source of truth once it has happened. A throwaway logger is fine here: this is a
// one-time startup check before Serilog exists yet, and any read failure already logs
// through EnrolledStateStore's own error handling and is treated as "not enrolled".
var enrolledState = new EnrolledStateStore(Options.Create(controlAgentOptions), NullLogger<EnrolledStateStore>.Instance).TryLoad();
var backendUrlIsFromEnrollment = enrolledState is not null;
if (enrolledState is not null)
{
    backendOptions.Enabled = true;
    backendOptions.Url = enrolledState.BackendUrl;
}

builder.Logging.ClearProviders();
builder.Services.AddSerilog((services, loggerConfiguration) => loggerConfiguration
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(controlAgentOptions.LogsDirectory, "controlagent-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}"));

// Fail fast on an unsafe backend configuration - never silently allow an insecure ws://
// connection unless the operator has explicitly opted into development mode. This check
// does not apply to a URL that came from enrollment: that value was issued by an
// authenticated backend response, not typed by a human into a config file, so the
// human-error guard rail it exists for does not apply.
if (backendOptions.Enabled)
{
    var isInsecureWs = backendOptions.Url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase);
    if (isInsecureWs && !backendOptions.DevelopmentAllowInsecureWs && !backendUrlIsFromEnrollment)
    {
        throw new InvalidOperationException(
            $"BackendConnection.Url ('{backendOptions.Url}') uses insecure ws://, but " +
            $"BackendConnection.DevelopmentAllowInsecureWs is false. Either use a wss:// URL, " +
            $"or set DevelopmentAllowInsecureWs to true for LOCAL TESTING ONLY. Refusing to start.");
    }

    if (string.IsNullOrWhiteSpace(backendOptions.Url))
    {
        throw new InvalidOperationException("BackendConnection.Enabled is true but BackendConnection.Url is empty.");
    }
}

if (!controlAgentOptions.LocalFileModeEnabled && !backendOptions.Enabled)
{
    Log.Warning("Both ControlAgent.LocalFileModeEnabled and BackendConnection.Enabled are false - this agent will not receive any commands from any source.");
}

// Runs as a normal console app under `dotnet run`; automatically switches to Windows
// Service lifetime when launched by the Service Control Manager. See
// docs/WINDOWS_SERVICE_INSTALLATION.md for how to install it as CloudOrcControlAgent.
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "CloudOrcControlAgent";
});

// Registered as the already-computed instance (rather than bound fresh from config again)
// so every consumer sees the same, possibly enrollment-overridden, Url/Enabled values.
builder.Services.AddSingleton<IOptions<BackendConnectionOptions>>(Options.Create(backendOptions));

builder.Services.AddSingleton<EnrolledStateStore>();
builder.Services.AddSingleton<ControlAgentHealthState>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<BackupPaths>();
builder.Services.AddSingleton<BackendLinkState>();

// ---- Durable local state (CO-DEV-BKP-001 §3/§8/§11/§13): always available, even before activation.
builder.Services.AddSingleton(sp => new AgentStateDatabase(
    sp.GetRequiredService<BackupPaths>().StateDatabase,
    sp.GetRequiredService<ILogger<AgentStateDatabase>>()));
builder.Services.AddSingleton(sp => new CommandInboxStore(sp.GetRequiredService<AgentStateDatabase>()));
builder.Services.AddSingleton(sp => new OutboxStore(sp.GetRequiredService<AgentStateDatabase>()));
builder.Services.AddSingleton(sp => new BackupPolicyStore(sp.GetRequiredService<AgentStateDatabase>()));
builder.Services.AddSingleton(sp => new BackupJobStore(sp.GetRequiredService<AgentStateDatabase>()));
builder.Services.AddHostedService<DurableStateRetentionService>();

// ---- Agent Core's own (parent) budget, §7: measure, trim when idle, flag breaches.
builder.Services.AddSingleton<CoreBudgetMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CoreBudgetMonitor>());

// ---- Local status IPC for the optional tray (§4): works enrolled or not.
builder.Services.AddSingleton<ActivationService>();
builder.Services.AddHostedService<AgentStatusPipeServer>();
// Remote Workspace floating panel (handoff v1.2 §47): per-user WorkspaceUI talks to this pipe.
builder.Services.AddSingleton<CloudOrc.ControlAgent.Workspace.WorkspaceHeartbeats>();
if (!isTallyLocal)
{
    builder.Services.AddHostedService<CloudOrc.ControlAgent.Workspace.WorkspacePipeServer>();
}
builder.Services.AddSingleton<ICommandQueue, InMemoryCommandQueue>();
builder.Services.AddSingleton<IPowerShellExecutor, PowerShellCommandExecutor>();
builder.Services.AddSingleton<IRdpOsBuildDetector, WindowsRdpOsBuildDetector>();
builder.Services.AddSingleton<IRdpPolicyRegistryAccessor, WindowsRdpPolicyRegistryAccessor>();
builder.Services.AddSingleton<IRdpTransferPolicyExecutor, WindowsRdpTransferPolicyManager>();

if (controlAgentOptions.LocalFileModeEnabled)
{
    builder.Services.AddSingleton<ICommandSource, LocalFileCommandSource>();
    builder.Services.AddSingleton<ICommandResultSink, LocalFileResultSink>();
}

if (backendOptions.Enabled)
{
    builder.Services.AddSingleton<AgentIdentityProvider>();
    builder.Services.AddSingleton(sp => sp.GetRequiredService<AgentIdentityProvider>().GetIdentity());
    builder.Services.AddSingleton<OutgoingMessageChannel>();
    builder.Services.AddSingleton<WssCommandSource>();
    builder.Services.AddSingleton<ICommandSource>(sp => sp.GetRequiredService<WssCommandSource>());
    builder.Services.AddSingleton<ICommandResultSink, WssResultSink>();
    builder.Services.AddSingleton<ICommandStatusPublisher, BackendCommandStatusPublisher>();
    builder.Services.AddSingleton<TelemetryCollector>();

    // ---- Transport: renewable credential, HTTPS control plane, device key, capability profile.
    builder.Services.AddSingleton<AgentCredentialProvider>();
    builder.Services.AddSingleton<BackendApiClient>();
    builder.Services.AddSingleton(_ => new DeviceKeyStore());
    builder.Services.AddSingleton<SessionRenewalService>();
    builder.Services.AddSingleton<ISessionRenewer>(sp => sp.GetRequiredService<SessionRenewalService>());
    builder.Services.AddSingleton<IAgentCapabilitiesProvider, AgentCapabilitiesProvider>();
    builder.Services.AddHostedService<CredentialRenewalScheduler>();
    builder.Services.AddSingleton<CertificateRotationService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<CertificateRotationService>());
    builder.Services.AddSingleton<ITypedCommandHandler, CertificateRenewHandler>();

    // Remote Workspace / Secure Access / TSPlus fallback: CloudOrc servers only, never on a customer's Tally PC.
    if (!isTallyLocal)
    {
        // ---- Tally Agent token, server mode (Aiky Fusion §12): CloudOrcTallySetup.exe "On this CloudOrc server" /
        // tray / `tally-link --token` link THIS server's Tally over its own WebSocket.
        if (OperatingSystem.IsWindows())
        {
            builder.Services.AddSingleton<CloudOrc.ControlAgent.Tally.ITallyLinkTokenStore, CloudOrc.ControlAgent.Tally.DpapiTallyLinkTokenStore>();
            builder.Services.AddSingleton(sp => new CloudOrc.ControlAgent.Tally.TallyLinkService(
                sp.GetRequiredService<BackendLinkState>(),
                sp.GetRequiredService<OutgoingMessageChannel>(),
                sp.GetRequiredService<CloudOrc.ControlAgent.Tally.ITallyLinkTokenStore>(),
                sp.GetRequiredService<IOptions<ActivationOptions>>(),
                sp.GetRequiredService<ILogger<CloudOrc.ControlAgent.Tally.TallyLinkService>>()));
            builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudOrc.ControlAgent.Tally.TallyLinkService>());
        }

        // ---- Remote Workspace: short-lived WorkspaceUI token + per-session panel health.
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Workspace.IWorkspaceTokenIssuer, CloudOrc.ControlAgent.Workspace.BackendWorkspaceTokenIssuer>();
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Workspace.WorkspaceTokenBroker>();
        builder.Services.AddHostedService<CloudOrc.ControlAgent.Workspace.WorkspaceHealthReporter>();
        // Secure-Access Broker for the native Credential Provider (handoff §29–30). Offline grace is off by default.
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Workspace.ISecureAccessDecisionSource, CloudOrc.ControlAgent.Workspace.BackendSecureAccessDecisionSource>();
        builder.Services.AddSingleton(sp => new CloudOrc.ControlAgent.Workspace.SecureAccessBroker(
            sp.GetRequiredService<CloudOrc.ControlAgent.Workspace.ISecureAccessDecisionSource>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<CloudOrc.ControlAgent.Workspace.SecureAccessBroker>>())
        {
            OfflineGrace = TimeSpan.FromMinutes(Math.Max(0, builder.Configuration.GetValue<int>("Workspace:SecureAccessOfflineGraceMinutes")))
        });
        if (OperatingSystem.IsWindows())
        {
            builder.Services.AddHostedService<CloudOrc.ControlAgent.Workspace.SecureAccessPipeServer>();
            // Readiness evidence (TSPlus, remote-session listener, firewall, network) — observation only.
            builder.Services.AddHostedService<CloudOrc.ControlAgent.Workspace.EndpointHealthReporter>();
            // Session feed for the 2FA sign-in gate: pushed on change instead of being polled remotely.
            builder.Services.AddHostedService<CloudOrc.ControlAgent.Workspace.SessionFeedReporter>();
        }

        builder.Services.AddSingleton<ITypedCommandHandler, CloudOrc.ControlAgent.Workspace.WorkspaceUiRestartHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, CloudOrc.ControlAgent.Workspace.WorkspacePolicyRefreshHandler>();
        // Fallback switches (CloudOrc team kill switch -> fallback-team.json, desired-state sync) + Watch supervision.
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Workspace.WorkspaceFallbackSync>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudOrc.ControlAgent.Workspace.WorkspaceFallbackSync>());
        builder.Services.AddSingleton<ITypedCommandHandler, CloudOrc.ControlAgent.Workspace.WorkspaceFallbackSyncHandler>();
        if (OperatingSystem.IsWindows())
        {
            builder.Services.AddSingleton<CloudOrc.ControlAgent.Workspace.WatchdogGuard>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudOrc.ControlAgent.Workspace.WatchdogGuard>());
        }

        // Drive Guard: every customer user sees exactly C: + one allowed drive in Tally (policy from CloudOrc,
        // checked at sign-in, every ~90 s and by the Tally launcher through its own pipe).
        if (OperatingSystem.IsWindows())
        {
            builder.Services.AddSingleton(_ => new CloudOrc.ControlAgent.DriveGuard.DriveGuardStorage());
            builder.Services.AddSingleton<CloudOrc.ControlAgent.DriveGuard.IDriveGuardPlatform, CloudOrc.ControlAgent.DriveGuard.WindowsDriveGuardPlatform>();
            builder.Services.AddSingleton<CloudOrc.ControlAgent.DriveGuard.DriveGuardEngine>();
            builder.Services.AddSingleton<CloudOrc.ControlAgent.DriveGuard.DriveGuardService>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudOrc.ControlAgent.DriveGuard.DriveGuardService>());
            builder.Services.AddHostedService<CloudOrc.ControlAgent.DriveGuard.DriveGuardPipeServer>();
            builder.Services.AddSingleton<ITypedCommandHandler, CloudOrc.ControlAgent.DriveGuard.DriveGuardRefreshHandler>();
        }

        // Provisioning Engine: per-server lanes - one typed job per provisioning (customer / user / publish),
        // durable, FAST/NORMAL/HEAVY slots, retries, heartbeat. Idle until the backend sends provision.job.submit.
        if (OperatingSystem.IsWindows() && provisioningOptions.Enabled)
        {
            CloudOrc.ControlAgent.Provisioning.ProvisioningRegistration.Add(builder.Services, provisioningOptions, controlAgentOptions);
        }
    }

    // ---- Durable outbox delivery (§11 at-least-once) + updater result reporting (§13).
    builder.Services.AddSingleton<OutboxDispatcherService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxDispatcherService>());
    builder.Services.AddHostedService<UpdateResultReporter>();

    // ---- Typed commands (§10): allow-listed, versioned, idempotent via the durable inbox.
    builder.Services.AddSingleton(sp => new CommandSignatureVerifier(
        sp.GetRequiredService<EnrolledStateStore>().TryLoad()?.CommandSigningPublicKey,
        controlAgentOptions.RequireSignedTypedCommands,
        sp.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton(sp => new TypedCommandDispatcher(
        sp.GetServices<ITypedCommandHandler>(),
        sp.GetRequiredService<CommandInboxStore>(),
        sp.GetRequiredService<OutgoingMessageChannel>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<TypedCommandDispatcher>>(),
        sp.GetRequiredService<CommandSignatureVerifier>()));
    builder.Services.AddSingleton<ITypedCommandRouter>(sp => sp.GetRequiredService<TypedCommandDispatcher>());
    builder.Services.AddSingleton<ITypedCommandHandler, AgentUpdateHandler>();
    builder.Services.AddSingleton<ITypedCommandHandler, CredentialRenewHandler>();
    if (!isTallyLocal)
    {
        // Server-only typed commands: install the separate Backup Agent; file.fetch (Explorer uploads onto this server).
        builder.Services.AddSingleton<ITypedCommandHandler, BackupAgentInstallHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler>(sp => new CloudOrc.ControlAgent.FileTransfer.FileFetchHandler(
            sp.GetRequiredService<IOptions<CloudOrc.ControlAgent.FileTransfer.FileFetchOptions>>(),
            sp.GetRequiredService<IOptions<BackendConnectionOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CloudOrc.ControlAgent.FileTransfer.FileFetchHandler>>()));
    }

    // tally.http.post (Integration Bridge): one bounded HTTP call to Tally on 127.0.0.1 instead of a PowerShell
    // script per call. Advertised in HELLO only when enabled (AgentCapabilitiesProvider).
    var tallyGatewayOptions = builder.Configuration.GetSection(CloudOrc.ControlAgent.Tally.TallyGatewayOptions.SectionName).Get<CloudOrc.ControlAgent.Tally.TallyGatewayOptions>()
        ?? new CloudOrc.ControlAgent.Tally.TallyGatewayOptions();
    if (tallyGatewayOptions.Enabled)
    {
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Tally.IListeningPortSource, CloudOrc.ControlAgent.Tally.WindowsListeningPortSource>();
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Tally.TallyPortAllowlist>();
        builder.Services.AddSingleton(sp => new CloudOrc.ControlAgent.Tally.TallyNonceCache(sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Tally.TallyRequestValidator>();
        // CPU-aware governor: background Tally work backs off when the server is busy (people use Tally there).
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Tally.ITallyLoadSignal>(sp =>
            new CloudOrc.ControlAgent.Tally.WindowsCpuLoadSignal(sp.GetRequiredService<TimeProvider>()));
        // tally-gateway-YYYYMMDD.log: one JSON line per Tally command, readable (not writable) by local Users.
        builder.Services.AddSingleton(sp => new CloudOrc.ControlAgent.Tally.TallyGatewayLog(
            controlAgentOptions.LogsDirectory,
            sp.GetRequiredService<IOptions<CloudOrc.ControlAgent.Tally.TallyGatewayOptions>>().Value,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CloudOrc.ControlAgent.Tally.TallyGatewayLog>>()));
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Tally.TallyInstanceDirectory>();
        builder.Services.AddSingleton(sp =>
        {
            var health = sp.GetRequiredService<ControlAgentHealthState>();
            return new CloudOrc.ControlAgent.Tally.TallyHttpGateway(
                sp.GetRequiredService<IOptions<CloudOrc.ControlAgent.Tally.TallyGatewayOptions>>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CloudOrc.ControlAgent.Tally.TallyHttpGateway>>(),
                transport: null,
                load: sp.GetRequiredService<CloudOrc.ControlAgent.Tally.ITallyLoadSignal>(),
                time: sp.GetRequiredService<TimeProvider>(),
                directory: sp.GetRequiredService<CloudOrc.ControlAgent.Tally.TallyInstanceDirectory>(),
                log: sp.GetRequiredService<CloudOrc.ControlAgent.Tally.TallyGatewayLog>(),
                agentVersion: sp.GetRequiredService<AgentIdentity>().AgentVersion,
                onActiveCallsChanged: health.SetTallyCalls);
        });
        builder.Services.AddSingleton<ITypedCommandHandler>(sp => new CloudOrc.ControlAgent.Tally.TallyHttpPostHandler(
            sp.GetRequiredService<CloudOrc.ControlAgent.Tally.TallyRequestValidator>(),
            sp.GetRequiredService<CloudOrc.ControlAgent.Tally.TallyPortAllowlist>(),
            sp.GetRequiredService<CloudOrc.ControlAgent.Tally.TallyHttpGateway>(),
            sp.GetRequiredService<AgentIdentity>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<CloudOrc.ControlAgent.Tally.TallyGatewayOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CloudOrc.ControlAgent.Tally.TallyHttpPostHandler>>(),
            sp.GetRequiredService<CloudOrc.ControlAgent.Tally.TallyGatewayLog>()));
        // agent.logs.tail: the portal reads the tally-gateway log without anybody logging into the PC.
        builder.Services.AddSingleton<ITypedCommandHandler, CloudOrc.ControlAgent.Tally.AgentLogsTailHandler>();
        builder.Services.AddHostedService<CloudOrc.ControlAgent.Tally.TallyPortRescanService>();
        if (tallyGatewayOptions.InventoryEnabled)
        {
            // TALLY_INVENTORY: loaded companies + AlterIDs, so the backend pulls only what changed.
            builder.Services.AddHostedService(sp => CloudOrc.ControlAgent.Tally.TallyInventoryService.Create(
                sp, sp.GetRequiredService<ControlAgentHealthState>()));
        }
    }

    if (backupOptions.Enabled)
    {
        // ---- Backup capability host (§3 Agent Core / Worker, §7 governor, §8 admission/leases).
        builder.Services.AddSingleton<IBackupControlPlane, BackupControlPlane>();
        builder.Services.AddSingleton<IResourceGovernor, WindowsResourceGovernor>();
        builder.Services.AddSingleton<IWorkerHost, ProcessWorkerHost>();
        builder.Services.AddSingleton(sp =>
        {
            var recorder = new JobEventRecorder(
                sp.GetRequiredService<BackupJobStore>(),
                sp.GetRequiredService<AgentIdentity>().AgentId,
                sp.GetRequiredService<TimeProvider>(),
                TimeSpan.FromSeconds(Math.Max(5, backupOptions.ProgressEventIntervalSeconds)));
            var dispatcher = sp.GetRequiredService<OutboxDispatcherService>();
            recorder.EventQueued += dispatcher.Wake;
            return recorder;
        });
        builder.Services.AddSingleton<BackupJobRunner>();
        builder.Services.AddSingleton<BackupJobCoordinator>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<BackupJobCoordinator>());
        builder.Services.AddSingleton<BackupSchedulerService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<BackupSchedulerService>());

        builder.Services.AddSingleton<ITypedCommandHandler, PolicyApplyHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, PolicyRemoveHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, BackupRunHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, JobCancelHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, VerifyHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, MaintenanceHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, RestoreExecuteHandler>();
    }

    if (backupOptions.Enabled || syncOptions.Enabled)
    {
        // discovery.browse (read-only folder picker): the backup "what to back up" picker AND the AikySpace
        // "Add folder to sync" picker. A server whose backup is delegated to the separate Backup Agent still
        // syncs, so its folders must be listable by this agent too.
        builder.Services.AddSingleton<ITypedCommandHandler, DiscoveryBrowseHandler>();
    }

    if (syncOptions.Enabled)
    {
        // ---- AikySpace one-way selective sync (spec §08). Own SQLite file + own hosted service:
        // independent of backup jobs, never blocks them, rollback-safe (see SyncDatabase).
        builder.Services.AddSingleton(sp => new CloudOrc.ControlAgent.Sync.SyncDatabase(
            Path.Combine(Path.GetDirectoryName(sp.GetRequiredService<BackupPaths>().StateDatabase)!, "sync.db"),
            sp.GetRequiredService<ILogger<CloudOrc.ControlAgent.Sync.SyncDatabase>>()));
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Sync.SyncStore>();
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Sync.SyncTransport>();
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Sync.SyncCoordinator>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudOrc.ControlAgent.Sync.SyncCoordinator>());
        builder.Services.AddSingleton<ITypedCommandHandler, SyncPolicyApplyHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncPolicyRemoveHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncPauseHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncResumeHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncRescanHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncRevokeHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, SyncEstimateHandler>();     // AikyDoc §04A bulk estimate
        builder.Services.AddSingleton<ITypedCommandHandler, SyncStatusHandler>();       // AikyDoc SA-02 per-file status
        builder.Services.AddSingleton<ITypedCommandHandler, SyncRetryFilesHandler>();   // AikyDoc ST-10 retry failed only
    }

    if (tallyOptions.Enabled && OperatingSystem.IsWindows())
    {
        // ---- Hosted "Connect Tally": one Tally Connector per subscription, inside this process (no download/service).
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Tally.ILegacyTallyServices, CloudOrc.ControlAgent.Tally.WindowsLegacyTallyServices>();
        builder.Services.AddSingleton<CloudOrc.ControlAgent.Tally.TallyHostManager>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudOrc.ControlAgent.Tally.TallyHostManager>());
        builder.Services.AddSingleton<ITypedCommandHandler, CloudOrc.ControlAgent.Tally.TallyApplyHandler>();
        builder.Services.AddSingleton<ITypedCommandHandler, CloudOrc.ControlAgent.Tally.TallyRemoveHandler>();
    }

    builder.Services.AddHostedService(sp => new BackendConnectionService(
        sp.GetRequiredService<IOptions<BackendConnectionOptions>>(),
        sp.GetRequiredService<AgentIdentity>(),
        sp.GetRequiredService<OutgoingMessageChannel>(),
        sp.GetRequiredService<WssCommandSource>(),
        sp.GetRequiredService<ControlAgentHealthState>(),
        sp.GetRequiredService<ILogger<BackendConnectionService>>(),
        sp.GetRequiredService<AgentCredentialProvider>(),
        sp.GetRequiredService<ITypedCommandRouter>(),
        sp.GetRequiredService<IAgentCapabilitiesProvider>(),
        sp.GetRequiredService<ISessionRenewer>(),
        sp.GetRequiredService<BackendLinkState>(),
        sp.GetRequiredService<IOptions<ControlAgentOptions>>(),
        sp.GetRequiredService<EnrolledStateStore>()));
    builder.Services.AddHostedService<HeartbeatPublisherService>();
    builder.Services.AddHostedService<TelemetryPublisherService>();
}
else
{
    builder.Services.AddSingleton<ICommandStatusPublisher, NullCommandStatusPublisher>();
}

builder.Services.AddHostedService<CommandDetectionService>();
builder.Services.AddHostedService<CommandProcessingService>();
builder.Services.AddHostedService<HealthPipeServer>();

var host = builder.Build();

try
{
    Log.Information(
        "CloudOrc Control Agent starting. Data directory: {DataDirectory}. LocalFileMode={LocalFileMode}, BackendConnection={BackendEnabled}, Enrolled={Enrolled}.",
        controlAgentOptions.DataDirectory, controlAgentOptions.LocalFileModeEnabled, backendOptions.Enabled, backendUrlIsFromEnrollment);
    if (backupDelegated)
    {
        Log.Information("The CloudOrc Backup Agent is installed on this server - backup is handled by it, not by the Control Agent.");
    }
    host.Run();
}
finally
{
    Log.CloseAndFlush();
}

return 0;
