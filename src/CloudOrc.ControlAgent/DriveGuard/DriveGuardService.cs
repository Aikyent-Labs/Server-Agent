using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.DriveGuard;
using CloudOrc.Agent.Contracts.Versioning;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Transport;
using CloudOrc.ControlAgent.Workspace;
using Microsoft.Extensions.Logging;

namespace CloudOrc.ControlAgent.DriveGuard;

/// <summary>
/// Drive Guard background service (inside the Control Agent, LocalSystem). Keeps "exactly C: + one allowed drive"
/// true for every customer user on this server:
/// <list type="bullet">
/// <item>policy: GET from CloudOrc every 5 minutes and at once on drive.guard.refresh; the last one is kept on
/// disk, so the guard keeps working while CloudOrc is unreachable;</item>
/// <item>full round every policy interval (default 90 s, below-normal priority); a routine round only reads
/// drive-root ACLs and writes nothing unless something drifted;</item>
/// <item>a user who signs in is checked within ~5 s (session list, same source as the 2FA session feed);</item>
/// <item>the Tally launcher asks through <see cref="DriveGuardPipeServer"/> right before Tally starts;</item>
/// <item>status to CloudOrc only when a user's result changes, plus a heartbeat every 10 minutes.</item>
/// </list>
/// Off when the policy says enabled=false (kill switch per server, no agent restart).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DriveGuardService(
    BackendApiClient api,
    DriveGuardStorage storage,
    DriveGuardEngine engine,
    TimeProvider time,
    ILogger<DriveGuardService> logger) : BackgroundService
{
    private static readonly TimeSpan PolicyRefresh = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SessionPoll = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(10);
    private const int DefaultIntervalSeconds = 90;

    private readonly SemaphoreSlim _work = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Dictionary<string, string> _lastUserSignature = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _agentVersion = AgentVersionInfo.GetVersion(typeof(DriveGuardService).Assembly);
    private DriveGuardPolicy? _policy;
    private string? _lastServerSignature;
    private DateTimeOffset _lastPolicyFetch = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRound = DateTimeOffset.MinValue;
    private DateTimeOffset _lastStatusSent = DateTimeOffset.MinValue;
    private bool _refreshRequested = true;
    private bool _startupSent;
    private HashSet<string> _knownSessions = new(StringComparer.OrdinalIgnoreCase);

    public DriveGuardPolicy? Policy => _policy;

    /// <summary>drive.guard.refresh: fetch the policy and run a full round now.</summary>
    public void RequestRefresh()
    {
        // "Check now" / policy change: report every user again, not only the ones that changed - CloudOrc may have
        // lost its copy (backend restart before migration 0502, new admin view).
        lock (_lastUserSignature) { _lastUserSignature.Clear(); }
        _refreshRequested = true;
        try { _wake.Release(); } catch (SemaphoreFullException) { /* already requested */ }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _policy = storage.LoadPolicy();
        logger.LogInformation("Drive Guard starting (cached policy: {Users} user(s), enabled={Enabled}).",
            _policy?.Users.Count ?? 0, _policy?.Enabled ?? false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Never let the guard die: one bad tick is skipped.
                logger.LogWarning(ex, "Drive Guard tick failed.");
            }

            try
            {
                await _wake.WaitAsync(SessionPoll, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var fullRound = false;
        if (_refreshRequested || now - _lastPolicyFetch >= PolicyRefresh)
        {
            var refreshed = _refreshRequested;
            _refreshRequested = false;
            _lastPolicyFetch = now;
            var changed = await FetchPolicyAsync(cancellationToken).ConfigureAwait(false);
            fullRound = changed || refreshed;
        }

        var policy = _policy;
        if (policy is null || !policy.Enabled)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Clamp(policy.IntervalSeconds <= 0 ? DefaultIntervalSeconds : policy.IntervalSeconds, 60, 600));
        if (fullRound || now - _lastRound >= interval)
        {
            await RunRoundAsync(policy, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Sign-ins between rounds: check just those users.
        var signedIn = NewSignIns();
        if (signedIn.Count > 0)
        {
            await CheckUsersAsync(policy, signedIn, cancellationToken).ConfigureAwait(false);
        }
        else if (now - _lastStatusSent >= Heartbeat)
        {
            await SendStatusAsync(policy, "HEARTBEAT", [], [], _lastSnapshotVolumes, _lastSnapshotSubst, 0, cancellationToken).ConfigureAwait(false);
        }
    }

    private IReadOnlyList<string> _lastSnapshotVolumes = [];
    private IReadOnlyList<string> _lastSnapshotSubst = [];

    internal async Task<bool> FetchPolicyAsync(CancellationToken cancellationToken)
    {
        if (!api.IsConfigured)
        {
            return false;
        }

        var response = await api.GetAsync(DriveGuardProtocol.PolicyRoute, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess || string.IsNullOrWhiteSpace(response.Body))
        {
            // Offline / old backend (404): keep the last policy.
            return false;
        }

        DriveGuardPolicy? policy;
        try
        {
            policy = JsonSerializer.Deserialize<DriveGuardPolicy>(response.Body, DriveGuardProtocol.JsonOptions);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Drive Guard policy could not be read; the last policy stays in force.");
            return false;
        }

        if (policy is null)
        {
            return false;
        }

        var changed = !string.Equals(policy.Revision, _policy?.Revision, StringComparison.Ordinal) || policy.Enabled != _policy?.Enabled;
        _policy = policy;
        if (changed)
        {
            storage.SavePolicy(policy);
            lock (_lastUserSignature) { _lastUserSignature.Clear(); } // report every user against the new policy
            logger.LogInformation("Drive Guard policy {Revision}: enabled={Enabled}, {Users} user(s), launch={Launch}, removeStray={Stray}.",
                policy.Revision, policy.Enabled, policy.Users.Count, policy.LaunchMode, policy.RemoveStraySubst);
        }

        return changed;
    }

    private async Task RunRoundAsync(DriveGuardPolicy policy, CancellationToken cancellationToken)
    {
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        DriveGuardRound round;
        long elapsedMs;
        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        try
        {
            thread.Priority = ThreadPriority.BelowNormal;
            var watch = Stopwatch.StartNew();
            round = engine.Run(policy, time.GetUtcNow());
            elapsedMs = watch.ElapsedMilliseconds;
        }
        finally
        {
            thread.Priority = priority;
            _work.Release();
        }

        _lastRound = time.GetUtcNow();
        _knownSessions = ActiveSessionKeys();
        _lastSnapshotVolumes = round.Snapshot.Volumes.Select(v => v.ToString()).ToList();
        _lastSnapshotSubst = round.Snapshot.MachineSubst.Select(kv => $"{kv.Key}={kv.Value}").ToList();
        foreach (var u in round.Users.Where(u => u.Fixed.Count > 0))
        {
            logger.LogInformation("Drive Guard fixed {User}: {Fixed}.", u.Username, string.Join(", ", u.Fixed));
        }

        foreach (var issue in round.ServerIssues)
        {
            logger.LogWarning("Drive Guard: {Code} {Letter} {Detail}.", issue.Code, issue.Letter, issue.Detail);
        }

        var reason = _startupSent ? "CHANGE" : "STARTUP";
        var changedUsers = _startupSent ? ChangedOnly(round.Users) : Remember(round.Users);
        var serverSignature = string.Join("|", round.ServerIssues.Select(i => $"{i.Code}:{i.Letter}:{i.Detail}"));
        var serverChanged = !string.Equals(serverSignature, _lastServerSignature, StringComparison.Ordinal);
        if (!_startupSent || changedUsers.Count > 0 || serverChanged || time.GetUtcNow() - _lastStatusSent >= Heartbeat)
        {
            if (_startupSent && changedUsers.Count == 0 && !serverChanged)
            {
                reason = "HEARTBEAT";
            }

            if (await SendStatusAsync(policy, reason, changedUsers, round.ServerIssues, _lastSnapshotVolumes, _lastSnapshotSubst, elapsedMs, cancellationToken, round.Users.Count).ConfigureAwait(false))
            {
                _startupSent = true;
                _lastServerSignature = serverSignature;
            }
        }
    }

    private async Task CheckUsersAsync(DriveGuardPolicy policy, IReadOnlyCollection<string> usernames, CancellationToken cancellationToken)
    {
        var results = new List<DriveGuardUserStatus>();
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = engine.ReadSnapshot();
            if (snapshot.Volumes.Count == 0)
            {
                return;
            }

            foreach (var name in usernames)
            {
                var user = policy.Users.FirstOrDefault(u => string.Equals(u.Username?.Trim(), name, StringComparison.OrdinalIgnoreCase));
                if (user is not null)
                {
                    results.Add(engine.CheckUser(policy, user, snapshot, time.GetUtcNow()));
                }
            }
        }
        finally
        {
            _work.Release();
        }

        foreach (var u in results.Where(u => u.Fixed.Count > 0))
        {
            logger.LogInformation("Drive Guard fixed {User} at sign-in: {Fixed}.", u.Username, string.Join(", ", u.Fixed));
        }

        var changed = ChangedOnly(results);
        if (changed.Count > 0)
        {
            await SendStatusAsync(policy, "CHANGE", changed, [], _lastSnapshotVolumes, _lastSnapshotSubst, 0, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The Tally launcher's check (pipe). Serialized with the rounds so two fixes never overlap.</summary>
    public async Task<DriveGuardPipeResponse> CheckLaunchAsync(string username, IReadOnlyList<string> visible, bool final, CancellationToken cancellationToken)
    {
        DriveGuardLaunchDecision decision;
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            decision = engine.CheckLaunch(_policy, username, visible, final, time.GetUtcNow());
        }
        finally
        {
            _work.Release();
        }

        if (decision.Status is { } status && _policy is { } policy)
        {
            if (decision.Response.Verdict == DriveGuardVerdicts.Wrong)
            {
                logger.LogWarning("Drive Guard: Tally launch for {User} saw wrong drives ({Visible}); launch mode {Mode}.",
                    username, string.Join(",", visible), decision.Response.LaunchMode);
                lock (_lastUserSignature) { _lastUserSignature.Remove(username); } // force the report
            }

            var changed = ChangedOnly([status]);
            if (changed.Count > 0)
            {
                _ = SendStatusAsync(policy, "LAUNCH", changed, [], _lastSnapshotVolumes, _lastSnapshotSubst, 0, CancellationToken.None);
            }
        }

        return decision.Response;
    }

    private List<DriveGuardUserStatus> ChangedOnly(IEnumerable<DriveGuardUserStatus> users)
    {
        var changed = new List<DriveGuardUserStatus>();
        lock (_lastUserSignature)
        {
        foreach (var u in users)
        {
            var signature = Signature(u);
            if (u.Username is null)
            {
                continue;
            }

            if (!_lastUserSignature.TryGetValue(u.Username, out var last) || last != signature || u.Fixed.Count > 0)
            {
                _lastUserSignature[u.Username] = signature;
                changed.Add(u);
            }
        }
        }

        return changed;
    }

    private List<DriveGuardUserStatus> Remember(IReadOnlyList<DriveGuardUserStatus> users)
    {
        lock (_lastUserSignature)
        {
            foreach (var u in users.Where(u => u.Username is not null))
            {
                _lastUserSignature[u.Username!] = Signature(u);
            }
        }

        return users.ToList();
    }

    private static string Signature(DriveGuardUserStatus u) =>
        $"{u.State}|{u.Mode}|{string.Join(",", u.AllowedLetters)}|{string.Join(",", u.HiddenLetters)}|{string.Join(",", u.Issues.Select(i => $"{i.Code}:{i.Letter}"))}|{string.Join(",", u.LaunchVisible ?? [])}";

    private async Task<bool> SendStatusAsync(
        DriveGuardPolicy policy,
        string reason,
        IReadOnlyList<DriveGuardUserStatus> users,
        IReadOnlyList<DriveGuardIssue> serverIssues,
        IReadOnlyList<string> volumes,
        IReadOnlyList<string> machineSubst,
        long roundMs,
        CancellationToken cancellationToken,
        int userCount = -1)
    {
        if (!api.IsConfigured)
        {
            return false;
        }

        var report = new DriveGuardStatusReport
        {
            AgentVersion = _agentVersion,
            PolicyRevision = policy.Revision,
            Reason = reason,
            CheckedAt = time.GetUtcNow(),
            Volumes = volumes,
            MachineSubst = machineSubst,
            ServerIssues = serverIssues,
            Users = users.Take(500).ToList(),
            UserCount = userCount >= 0 ? userCount : policy.Users.Count,
            RoundMs = roundMs
        };
        try
        {
            var body = JsonSerializer.Serialize(report, DriveGuardProtocol.JsonOptions);
            var response = await api.PostJsonStringAsync(DriveGuardProtocol.StatusRoute, body, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccess)
            {
                _lastStatusSent = time.GetUtcNow();
                return true;
            }

            logger.LogDebug("Drive Guard status not accepted: {Outcome}.", response.Describe());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Drive Guard status send failed.");
        }

        // Not delivered: report these users again next time.
        lock (_lastUserSignature)
        {
            foreach (var u in users.Where(u => u.Username is not null))
            {
                _lastUserSignature.Remove(u.Username!);
            }
        }

        return false;
    }

    /// <summary>Usernames that signed in (new active session) since the last look.</summary>
    private List<string> NewSignIns()
    {
        var current = ActiveSessionKeys();
        var fresh = current.Where(k => !_knownSessions.Contains(k)).Select(k => k[(k.IndexOf(':') + 1)..]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _knownSessions = current;
        return fresh;
    }

    private static HashSet<string> ActiveSessionKeys()
    {
        try
        {
            return SessionFeedReporter.Enumerate()
                .Where(r => !string.IsNullOrWhiteSpace(r.Username) && string.Equals(r.State, "Active", StringComparison.OrdinalIgnoreCase))
                .Select(r => $"{r.SessionId}:{r.Username}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}

/// <summary>drive.guard.refresh - the backend changed this server's drive policy: fetch it and check now.</summary>
[SupportedOSPlatform("windows")]
public sealed class DriveGuardRefreshHandler(DriveGuardService guard) : ITypedCommandHandler
{
    public string CommandType => DriveGuardCommandTypes.Refresh;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        guard.RequestRefresh();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = "Drive policy is being fetched; every user is checked within a few seconds." });
    }
}
