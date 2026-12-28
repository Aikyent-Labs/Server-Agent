using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.Detection;
using CloudOrc.TallyConnector.Documents;
using CloudOrc.TallyConnector.Registration;
using CloudOrc.TallyConnector.State;
using CloudOrc.TallyConnector.Tally;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector;

/// <summary>
/// Main poll loop: activation (config ActivationCode) → per poll: Tally company list → heartbeat (server
/// config) → PDF attachment → voucher detection per watched company → daily party sync → outbox caps.
/// Event sending runs separately in <see cref="Outbox.OutboxDispatcherService"/>.
/// </summary>
public sealed class ConnectorWorker(
    ConnectorRuntime runtime,
    ActivationService activation,
    ITallyGateway tally,
    ICloudOrcApi api,
    ConnectorStore store,
    DetectionService detection,
    PartySyncService partySync,
    DocRecordsService docRecords,
    PdfAttachmentService pdfs,
    TallyEndpoint endpoint,
    TallyPortDiscovery? discovery,
    IOptions<TallyConnectorOptions> options,
    TimeProvider time,
    ILogger<ConnectorWorker> logger) : BackgroundService
{
    private bool _loggedNotActivated;
    private bool? _lastTallyReachable;
    private string? _lastIssue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("CloudOrc Tally Connector {Version} starting (Tally {Host}:{Port}, users {Users}, state {State}).",
            ConnectorVersion.Current, endpoint.Host, endpoint.Port, string.IsNullOrWhiteSpace(options.Value.TallyWindowsUsers) ? "-" : options.Value.TallyWindowsUsers,
            options.Value.ResolvedStateDirectory);

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(Math.Clamp(options.Value.PollIntervalSeconds, 15, 3600));
            try
            {
                delay = await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Poll cycle failed.");
            }

            try
            {
                await Task.Delay(delay, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<TimeSpan> TickAsync(CancellationToken ct)
    {
        var defaultDelay = TimeSpan.FromSeconds(Math.Clamp(options.Value.PollIntervalSeconds, 15, 3600));
        runtime.Refresh();
        if (!runtime.IsActivated)
        {
            await TryConfiguredActivationAsync(ct).ConfigureAwait(false);
            runtime.Refresh();
        }

        if (!runtime.IsActivated)
        {
            if (!_loggedNotActivated && !runtime.AuthInvalid)
            {
                logger.LogWarning("Not activated. Run: CloudOrc.TallyConnector.exe --activate WATC-XXXX-XXXX (as Administrator).");
                _loggedNotActivated = true;
            }

            return TimeSpan.FromMinutes(1);
        }

        _loggedNotActivated = false;
        var connectorId = runtime.ConnectorId!;

        // 1. Tally (hosted server: first find the customer's own Tally and its port)
        var found = Discover();
        IReadOnlyList<TallyCompany> companies = [];
        var reachable = false;
        string? issue = found?.Issue;
        if (issue is null)
        {
            try
            {
                companies = await tally.GetCompaniesAsync(ct).ConfigureAwait(false);
                reachable = true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TallyResponseException && !ct.IsCancellationRequested)
            {
                issue = TallyIssues.NotReachable;
                if (_lastTallyReachable != false)
                {
                    logger.LogWarning("Tally is not reachable on {Host}:{Port} ({Error}). Is Tally running with the HTTP server (port) enabled?",
                        endpoint.Host, endpoint.Port, ex.Message);
                }
            }
        }

        if (issue != _lastIssue && issue is not null && issue != TallyIssues.NotReachable)
        {
            logger.LogWarning("Tally of {Users}: {Issue}.", CurrentUsersText(), issue);
        }

        _lastIssue = issue;

        if (reachable && _lastTallyReachable != true)
        {
            logger.LogInformation("Tally reachable: {Count} company(ies) loaded.", companies.Count);
        }

        _lastTallyReachable = reachable;

        // 2. Heartbeat (server config); offline → last stored config.
        var hb = await api.HeartbeatAsync(
            new HeartbeatRequest(companies.Select(c => new CompanyInfo(c.Guid, c.Name)).ToList(), reachable, store.QueueDepth(), ConnectorVersion.Current,
                found is null ? null : (found.Port ?? endpoint.Port), issue, found?.User), ct).ConfigureAwait(false);
        if (hb.StatusCode == 401)
        {
            runtime.MarkAuthInvalid();
            return TimeSpan.FromMinutes(1);
        }

        if (hb.IsSuccess && hb.Body?.Config is { } fresh)
        {
            runtime.SaveServerConfig(fresh);
        }
        else if (!hb.IsSuccess)
        {
            logger.LogDebug("Heartbeat failed ({Error}); using the last known configuration.", hb.Error);
        }

        var config = runtime.LoadServerConfig();
        var delay = config?.PollSeconds is int s ? TimeSpan.FromSeconds(Math.Clamp(s, 15, 3600)) : defaultDelay;

        // 3. PDFs for events detected in earlier polls (before detection, so a new event gets 2 full polls).
        IReadOnlyList<TallyCompany> printable = reachable ? companies : [];
        if (!string.IsNullOrWhiteSpace(options.Value.PdfExportFolder) || store.AwaitingPdf().Count > 0)
        {
            await pdfs.ProcessAsync(printable, config, justDetected: false, ct).ConfigureAwait(false);
        }

        // 4. Detection + party sync per watched company.
        if (reachable && config is not null)
        {
            var enabled = config.EnabledEventTypes();
            var printTypes = enabled.Where(config.PrintsFor).ToHashSet(StringComparer.Ordinal);
            foreach (var company in companies.Where(c => config.WatchesCompany(c.Guid)))
            {
                try
                {
                    await detection.ProcessCompanyAsync(connectorId, company, enabled, printTypes, ct).ConfigureAwait(false);
                    if (runtime.IsActivated)
                    {
                        await partySync.SyncIfDueAsync(company, ct).ConfigureAwait(false);
                        // AikyDoc: invoices / notes as business records (only when CloudOrc says AikyDoc is on)
                        await docRecords.SyncIfDueAsync(company, config, ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TallyResponseException && !ct.IsCancellationRequested)
                {
                    logger.LogWarning("Company {Company}: {Error}", company.Name, ex.Message);
                }
            }

            // 5. Tally's own invoice print for the events just found, so they need not wait for the next poll.
            if (printTypes.Count > 0)
            {
                await pdfs.ProcessAsync(companies, config, justDetected: true, ct).ConfigureAwait(false);
            }
        }
        else if (config is null)
        {
            logger.LogDebug("No server configuration yet - waiting for the first successful heartbeat before watching vouchers.");
        }

        store.EnforceCaps(time.GetUtcNow());
        return delay;
    }

    /// <summary>The customer's Windows users: the server's list (heartbeat) wins over the local setting.</summary>
    private IReadOnlyList<string> CurrentUsers()
    {
        var fromServer = runtime.LoadServerConfig()?.TallyWindowsUsers;
        return fromServer is { Count: > 0 }
            ? fromServer.Select(TallyPortDiscovery.NormalizeUser).Where(u => u.Length > 0).Distinct().ToList()
            : TallyPortDiscovery.ParseUsers(options.Value.TallyWindowsUsers);
    }

    private string CurrentUsersText() => string.Join(", ", CurrentUsers());

    /// <summary>null = single-user machine (no discovery): use TallyHost:TallyPort as configured.</summary>
    private TallyDiscovery? Discover()
    {
        if (discovery is null)
        {
            return null;
        }

        var users = CurrentUsers();
        if (users.Count == 0)
        {
            return null;
        }

        TallyDiscovery result;
        try
        {
            result = discovery.Discover(users, endpoint.ConfiguredPort);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ExternalException or EntryPointNotFoundException)
        {
            logger.LogDebug("Tally discovery failed ({Error}); using port {Port}.", ex.Message, endpoint.Port);
            return null;
        }

        if (result.Port is int port && endpoint.UsePort(port))
        {
            logger.LogInformation("Tally of {User} found on port {Port}.", result.User, port);
        }

        return result;
    }

    private async Task TryConfiguredActivationAsync(CancellationToken ct)
    {
        var code = options.Value.ActivationCode;
        if (string.IsNullOrWhiteSpace(code) || store.GetValue("config_activation_used") == code.Trim().ToUpperInvariant())
        {
            return;
        }

        var outcome = await activation.ActivateAsync(code, ct).ConfigureAwait(false);
        if (outcome is ActivationOutcome.Activated or ActivationOutcome.Rejected or ActivationOutcome.InvalidCode)
        {
            // A code is single-use: never retry the same configured code after a definitive answer.
            store.SetValue("config_activation_used", code.Trim().ToUpperInvariant());
        }
    }
}
