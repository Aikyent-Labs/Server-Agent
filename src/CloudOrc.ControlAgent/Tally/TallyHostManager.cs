using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Tally;
using CloudOrc.TallyConnector;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.Registration;
using CloudOrc.TallyConnector.State;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>A refused apply/remove: reason code + plain message for the customer.</summary>
public sealed class TallyCommandException(string reasonCode, string message) : Exception(message)
{
    public string ReasonCode { get; } = reasonCode;
}

/// <summary>Old separately installed connector services (CloudOrcTally_&lt;sub8&gt;), replaced by this module.</summary>
public interface ILegacyTallyServices
{
    /// <summary>Stops and deletes the service when it exists. true = it existed.</summary>
    bool RemoveIfPresent(string serviceName);

    bool AnyLeft();
}

public sealed class WindowsLegacyTallyServices(ILogger<WindowsLegacyTallyServices> logger) : ILegacyTallyServices
{
    public const string Prefix = "CloudOrcTally_";

    public bool RemoveIfPresent(string serviceName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var svc = System.ServiceProcess.ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
        if (svc is null)
        {
            return false;
        }

        try
        {
            if (svc.Status != System.ServiceProcess.ServiceControllerStatus.Stopped)
            {
                svc.Stop();
                svc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            logger.LogWarning(ex, "Old Tally connector service {Service} did not stop cleanly.", serviceName);
        }

        using var sc = Process.Start(new ProcessStartInfo("sc.exe", $"delete \"{serviceName}\"") { CreateNoWindow = true, UseShellExecute = false });
        sc?.WaitForExit(15_000);
        // the old exe may still be closing: wait until its process lets go of the state database
        Thread.Sleep(1500);
        logger.LogInformation("Removed the old Tally connector service {Service}; the Server Agent runs it now.", serviceName);
        return true;
    }

    public bool AnyLeft() =>
        OperatingSystem.IsWindows()
        && System.ServiceProcess.ServiceController.GetServices().Any(s => s.ServiceName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase));
}

/// <summary>What is kept on disk per subscription so the connectors start again after an agent restart (no secrets).</summary>
public sealed class TallySubscriptionSpec
{
    public string SubscriptionId { get; set; } = "";
    public string ApiBaseUrl { get; set; } = "";
    public bool AllowInsecureHttp { get; set; }
    public int TallyPort { get; set; }
    public string? WindowsUsers { get; set; }
    public string? TallyIni { get; set; }
}

/// <summary>
/// Hosted "Connect Tally": the Server Agent runs the Tally Connector of each subscription inside its own process -
/// the connector's own code (linked source files), its own services per subscription, its own state folder. No
/// download, no separate Windows service, no installer. apply/remove arrive as signed typed commands and answer at once.
/// One subscription failing never stops the others or the agent.
/// </summary>
public sealed class TallyHostManager : IHostedService, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly TallyOptions _options;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILegacyTallyServices _legacy;
    private readonly ILogger<TallyHostManager> _logger;
    private readonly Func<TallyConnectorOptions, IServiceCollection, IServiceCollection>? _configure;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Instance> _running = new(StringComparer.OrdinalIgnoreCase);

    public TallyHostManager(IOptions<TallyOptions> options, ILoggerFactory loggerFactory, ILegacyTallyServices legacy, ILogger<TallyHostManager> logger)
        : this(options.Value, loggerFactory, legacy, logger, null)
    {
    }

    /// <summary>Tests: <paramref name="configure"/> may replace connector services (e.g. the CloudOrc API).</summary>
    internal TallyHostManager(TallyOptions options, ILoggerFactory loggerFactory, ILegacyTallyServices legacy, ILogger<TallyHostManager> logger,
        Func<TallyConnectorOptions, IServiceCollection, IServiceCollection>? configure)
    {
        _options = options;
        _loggerFactory = loggerFactory;
        _legacy = legacy;
        _logger = logger;
        _configure = configure;
    }

    public static string KeyOf(string subscriptionId) => subscriptionId.Replace("-", "", StringComparison.Ordinal)[..8].ToLowerInvariant();

    public static string LegacyServiceName(string subscriptionId) => WindowsLegacyTallyServices.Prefix + KeyOf(subscriptionId);

    public string StateDirectoryFor(string subscriptionId) => Path.Combine(_options.StateRoot, "s-" + KeyOf(subscriptionId));

    private string SpecsFile => Path.Combine(_options.StateRoot, "agent-subscriptions.json");

    public IReadOnlyCollection<string> Running
    {
        get { lock (_running) { return _running.Keys.ToList(); } }
    }

    // ------------------------------------------------------------------ lifecycle
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // never hold up the agent's start: connectors come up in the background
        _ = Task.Run(async () =>
        {
            foreach (var spec in LoadSpecs())
            {
                try
                {
                    await _gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        await StartInstanceAsync(spec, activationCode: null, requireActivation: false, CancellationToken.None).ConfigureAwait(false);
                    }
                    finally
                    {
                        _gate.Release();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Tally connector of subscription {Sub} did not start.", spec.SubscriptionId);
                }
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        List<Instance> all;
        lock (_running)
        {
            all = _running.Values.ToList();
            _running.Clear();
        }

        foreach (var i in all)
        {
            await i.StopAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _gate.Dispose();
    }

    // ------------------------------------------------------------------ commands
    public async Task<TallyApplyResult> ApplyAsync(TallyApplyParameters p, CancellationToken cancellationToken)
    {
        var spec = Validate(p);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopInstanceAsync(spec.SubscriptionId).ConfigureAwait(false);
            // the old separate connector of this subscription holds the same state folder: stop it first
            var legacyRemoved = _legacy.RemoveIfPresent(LegacyServiceName(spec.SubscriptionId));
            if (legacyRemoved)
            {
                DeleteLegacyBinariesWhenUnused();
            }

            var ini = TallyIniEditor.Find(p.TallyIni, p.SearchRoot);
            spec.TallyIni = ini is not null && TallyIniEditor.SetPort(ini, spec.TallyPort, _logger) ? ini : null;

            var activated = await StartInstanceAsync(spec, p.ActivationCode, requireActivation: true, cancellationToken).ConfigureAwait(false);
            SaveSpec(spec);
            return new TallyApplyResult { Running = true, TallyIni = spec.TallyIni, LegacyRemoved = legacyRemoved, Activated = activated };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RemoveAsync(TallyRemoveParameters p, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(p.SubscriptionId, out _))
        {
            throw new TallyCommandException(TallyReasonCodes.Invalid, "subscriptionId is required.");
        }

        var id = p.SubscriptionId!;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var spec = LoadSpecs().FirstOrDefault(s => s.SubscriptionId.Equals(id, StringComparison.OrdinalIgnoreCase));
            var stopped = await StopInstanceAsync(id).ConfigureAwait(false);
            var legacy = _legacy.RemoveIfPresent(LegacyServiceName(id));
            if (legacy)
            {
                DeleteLegacyBinariesWhenUnused();
            }

            foreach (var ini in new[] { spec?.TallyIni, TallyIniEditor.IsTallyIni(p.TallyIni) ? p.TallyIni : null }.Where(x => x is not null).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                TallyIniEditor.Restore(ini!, _logger);
            }

            RemoveSpec(id);
            TryDeleteDirectory(StateDirectoryFor(id));
            return stopped || legacy || spec is not null;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ instances
    private TallySubscriptionSpec Validate(TallyApplyParameters p)
    {
        if (!Guid.TryParse(p.SubscriptionId, out _))
        {
            throw new TallyCommandException(TallyReasonCodes.Invalid, "subscriptionId is required.");
        }

        if (p.TallyPort is < 1024 or > 65535)
        {
            throw new TallyCommandException(TallyReasonCodes.Invalid, "tallyPort must be between 1024 and 65535.");
        }

        if (p.TallyIni is { Length: > 0 } && !TallyIniEditor.IsTallyIni(p.TallyIni))
        {
            throw new TallyCommandException(TallyReasonCodes.Invalid, "tallyIni must be the full path of a tally.ini file.");
        }

        if (p.SearchRoot is { Length: > 0 } && !Path.IsPathFullyQualified(p.SearchRoot))
        {
            throw new TallyCommandException(TallyReasonCodes.Invalid, "searchRoot must be a full path.");
        }

        var spec = new TallySubscriptionSpec
        {
            SubscriptionId = p.SubscriptionId!.ToLowerInvariant(),
            ApiBaseUrl = (p.ApiBaseUrl ?? "").Trim(),
            AllowInsecureHttp = p.AllowInsecureHttp,
            TallyPort = p.TallyPort,
            WindowsUsers = string.IsNullOrWhiteSpace(p.WindowsUsers) ? null : p.WindowsUsers.Trim(),
        };
        try
        {
            ConnectorOptionsFor(spec).ValidatedApiBase();
        }
        catch (InvalidOperationException ex)
        {
            throw new TallyCommandException(TallyReasonCodes.Invalid, ex.Message);
        }

        return spec;
    }

    private TallyConnectorOptions ConnectorOptionsFor(TallySubscriptionSpec spec) => new()
    {
        ApiBaseUrl = spec.ApiBaseUrl,
        DevelopmentAllowInsecureHttp = spec.AllowInsecureHttp,
        TallyHost = "127.0.0.1",
        TallyPort = spec.TallyPort,
        TallyWindowsUsers = spec.WindowsUsers,
        PollIntervalSeconds = Math.Clamp(_options.PollIntervalSeconds, 15, 3600),
        LookbackDays = 30,
        BackfillOnFirstRun = false,
        StateDirectory = StateDirectoryFor(spec.SubscriptionId),
    };

    /// <summary>Builds the subscription's connector, activates it when needed, starts its loops. Returns true when it activated now.</summary>
    private async Task<bool> StartInstanceAsync(TallySubscriptionSpec spec, string? activationCode, bool requireActivation, CancellationToken ct)
    {
        var connectorOptions = ConnectorOptionsFor(spec);
        Directory.CreateDirectory(connectorOptions.ResolvedStateDirectory);
        var services = new ServiceCollection();
        services.AddSingleton(_loggerFactory);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<IOptions<TallyConnectorOptions>>(Options.Create(connectorOptions));
        services.AddTallyConnectorCore();
        services.AddTallyConnectorWorkers();
        _configure?.Invoke(connectorOptions, services);
        var provider = services.BuildServiceProvider();
        var activatedNow = false;
        try
        {
            var runtime = provider.GetRequiredService<ConnectorRuntime>();
            runtime.Refresh();
            if (!runtime.IsActivated)
            {
                if (string.IsNullOrWhiteSpace(activationCode))
                {
                    if (requireActivation)
                    {
                        throw new TallyCommandException(TallyReasonCodes.StartFailed, "This subscription has no connector credential yet and no activation code was sent.");
                    }
                }
                else
                {
                    var outcome = await provider.GetRequiredService<ActivationService>().ActivateAsync(activationCode, ct).ConfigureAwait(false);
                    switch (outcome)
                    {
                        case ActivationOutcome.Activated:
                            activatedNow = true;
                            runtime.Refresh();
                            break;
                        case ActivationOutcome.Unreachable:
                            throw new TallyCommandException(TallyReasonCodes.StartFailed, "CloudOrc could not be reached from this server. Try again in a few minutes.");
                        default:
                            throw new TallyCommandException(TallyReasonCodes.StartFailed, "The activation code was not accepted. Try again.");
                    }
                }
            }

            var instance = new Instance(spec.SubscriptionId, provider, provider.GetServices<IHostedService>().ToList(), _logger);
            await instance.StartAsync(ct).ConfigureAwait(false);
            lock (_running)
            {
                _running[spec.SubscriptionId] = instance;
            }

            _logger.LogInformation("Tally connector of subscription {Sub} is running in the Server Agent (port {Port}).", spec.SubscriptionId, spec.TallyPort);
            return activatedNow;
        }
        catch
        {
            await provider.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<bool> StopInstanceAsync(string subscriptionId)
    {
        Instance? instance;
        lock (_running)
        {
            if (_running.Remove(subscriptionId, out instance) is false)
            {
                return false;
            }
        }

        await instance!.StopAsync().ConfigureAwait(false);
        return true;
    }

    private sealed class Instance(string subscriptionId, ServiceProvider provider, IReadOnlyList<IHostedService> loops, ILogger logger)
    {
        public async Task StartAsync(CancellationToken ct)
        {
            foreach (var loop in loops)
            {
                await loop.StartAsync(ct).ConfigureAwait(false);
            }
        }

        public async Task StopAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            foreach (var loop in loops.Reverse())
            {
                try
                {
                    await loop.StopAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Tally connector of subscription {Sub} did not stop cleanly.", subscriptionId);
                }
            }

            await provider.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ persisted list
    internal List<TallySubscriptionSpec> LoadSpecs()
    {
        try
        {
            return File.Exists(SpecsFile)
                ? JsonSerializer.Deserialize<List<TallySubscriptionSpec>>(File.ReadAllText(SpecsFile)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "The list of hosted Tally connectors could not be read.");
            return [];
        }
    }

    private void SaveSpec(TallySubscriptionSpec spec)
    {
        var all = LoadSpecs().Where(s => !s.SubscriptionId.Equals(spec.SubscriptionId, StringComparison.OrdinalIgnoreCase)).ToList();
        all.Add(spec);
        WriteSpecs(all);
    }

    private void RemoveSpec(string subscriptionId) =>
        WriteSpecs(LoadSpecs().Where(s => !s.SubscriptionId.Equals(subscriptionId, StringComparison.OrdinalIgnoreCase)).ToList());

    private void WriteSpecs(List<TallySubscriptionSpec> all)
    {
        Directory.CreateDirectory(_options.StateRoot);
        var tmp = SpecsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all, Json));
        File.Move(tmp, SpecsFile, overwrite: true);
    }

    private void DeleteLegacyBinariesWhenUnused()
    {
        try
        {
            if (!_legacy.AnyLeft())
            {
                TryDeleteDirectory(_options.LegacyBinRoot);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Old Tally connector binaries were not removed.");
        }
    }

    private void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete {Dir}.", dir);
        }
    }
}

/// <summary>
/// The subscription's own tally.ini gets its own port ("Client Server=Both", "ServerPort=&lt;port&gt;"), with a one-time
/// backup (tally.ini.cloudorc-bak) restored on remove. Same rules as the old installer script.
/// </summary>
public static class TallyIniEditor
{
    // Latin-1 maps every byte to one char and back: whatever code page the file uses, unchanged lines stay byte-identical.
    private static readonly Encoding Bytes = Encoding.Latin1;

    public static bool IsTallyIni(string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && Path.GetFileName(path).Equals("tally.ini", StringComparison.OrdinalIgnoreCase);

    /// <summary>The given tally.ini when it exists, else the first tally.ini next to a tally.exe under searchRoot (4 levels).</summary>
    public static string? Find(string? tallyIni, string? searchRoot)
    {
        if (IsTallyIni(tallyIni) && File.Exists(tallyIni))
        {
            return tallyIni;
        }

        if (string.IsNullOrWhiteSpace(searchRoot) || !Directory.Exists(searchRoot))
        {
            return null;
        }

        try
        {
            return Directory.EnumerateFiles(searchRoot, "tally.ini", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive })
                .FirstOrDefault(f => File.Exists(Path.Combine(Path.GetDirectoryName(f)!, "tally.exe")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool SetPort(string ini, int port, ILogger logger)
    {
        try
        {
            var bak = ini + ".cloudorc-bak";
            if (!File.Exists(bak))
            {
                File.Copy(ini, bak);
            }

            var lines = File.ReadAllLines(ini, Bytes).ToList();
            foreach (var (key, value) in new[] { ("Client Server", "Both"), ("ServerPort", port.ToString(System.Globalization.CultureInfo.InvariantCulture)) })
            {
                var rx = new System.Text.RegularExpressions.Regex(@"^\s*" + key.Replace(" ", @"\s*", StringComparison.Ordinal) + @"\s*=", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var at = lines.FindIndex(l => rx.IsMatch(l));
                if (at >= 0)
                {
                    lines[at] = key + "=" + value;
                }
                else
                {
                    var section = lines.FindIndex(l => l.Trim().Equals("[Tally]", StringComparison.OrdinalIgnoreCase));
                    if (section >= 0)
                    {
                        lines.Insert(section + 1, key + "=" + value);
                    }
                    else
                    {
                        lines.Add(key + "=" + value);
                    }
                }
            }

            File.WriteAllLines(ini, lines, Bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "tally.ini {Ini} could not be updated; the connector still finds Tally's port by itself.", ini);
            return false;
        }
    }

    public static void Restore(string ini, ILogger logger)
    {
        var bak = ini + ".cloudorc-bak";
        try
        {
            if (File.Exists(bak))
            {
                File.Copy(bak, ini, overwrite: true);
                File.Delete(bak);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "tally.ini {Ini} could not be restored.", ini);
        }
    }
}
