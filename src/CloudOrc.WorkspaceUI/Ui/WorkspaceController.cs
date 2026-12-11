using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudOrc.Agent.Contracts.Workspace;
using CloudOrc.WorkspaceUI.Services;

namespace CloudOrc.WorkspaceUI.Ui;

/// <summary>Row in "Running now": one app with its windows (RW-02).</summary>
public sealed class RunningAppVm : ObservableObject
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public string? PublishedAppId { get; init; }
    public ImageSource? Icon { get; init; }
    public required ObservableCollection<WindowVm> Windows { get; init; }
    public int Count => Windows.Count;
    public bool HasMany => Windows.Count > 1;
    public string Badge => Windows.Count > 1 ? Windows.Count.ToString() : string.Empty;
    public IntPtr FirstHandle => Windows.Count > 0 ? Windows[0].Handle : IntPtr.Zero;
    public string StateSummary => Windows.Count > 1 ? $"{Windows.Count} windows" : Windows.FirstOrDefault()?.State ?? string.Empty;
    /// <summary>Grey status dot when every window of the app is minimized, green otherwise.</summary>
    public bool AllMinimized => Windows.Count > 0 && Windows.All(w => w.IsMinimized);
    /// <summary>The app the user is working in (its window has the focus) - highlighted in the panel.</summary>
    public bool IsActive => Windows.Any(w => string.Equals(w.State, "Active", StringComparison.OrdinalIgnoreCase));

    /// <summary>The first (or only) window: the card's own Focus / Restore and more buttons act on it.</summary>
    public WindowVm? First => Windows.FirstOrDefault();
    /// <summary>Card subtitle: "Running (3 windows)" for a group, the window state for a single window.</summary>
    public string Summary => Windows.Count > 1 ? $"Running ({Windows.Count} windows)" : First?.StateLabel ?? string.Empty;
    /// <summary>"+ Open New" under the windows: a published app that may run another instance.</summary>
    public bool CanOpenNew { get; init; }

    private bool _expanded;
    public bool Expanded { get => _expanded; set { if (Set(ref _expanded, value)) Raise(nameof(ShowWindows)); } }
    public bool ShowWindows => HasMany && Expanded;

    /// <summary>Screen-reader name of the list item.</summary>
    public override string ToString() => $"{Name}, {StateSummary}";
}

public sealed class WindowVm
{
    public required IntPtr Handle { get; init; }
    public required string Title { get; init; }
    public required string State { get; init; }
    public bool IsMinimized => string.Equals(State, "Minimized", StringComparison.OrdinalIgnoreCase);
    public bool IsActive => string.Equals(State, "Active", StringComparison.OrdinalIgnoreCase);
    public string StateLabel => IsActive ? "Active (Foreground)" : IsMinimized ? "Minimized" : "Open";
    /// <summary>Row button: a minimized window is restored, any other is brought to the front.</summary>
    public string ActionText => IsMinimized ? "Restore" : "Focus";
    public string ActionGlyph => IsMinimized ? "\uE923" : "\uE7F4";
    public ImageSource? Icon { get; init; }
    public string AppName { get; init; } = string.Empty;
    /// <summary>The published app this window belongs to ("..." → Open new window starts another one).</summary>
    public string? PublishedAppId { get; init; }
    /// <summary>Executable of this window: an app that is not published (e.g. Explorer) is opened again from it.</summary>
    public string? ExePath { get; init; }
    public bool CanOpenNew { get; init; }

    public override string ToString() => $"{AppName}: {Title}, {State}";
}

public sealed class PublishedAppVm
{
    public required PublishedApp App { get; init; }
    public ImageSource? Icon { get; init; }
    public bool Running { get; init; }
    /// <summary>This app's window has the focus right now - the tile is highlighted.</summary>
    public bool Active { get; init; }
    public string Name => App.Name;
    public string StateText => Running ? "Running" : "Open";
    public string StatusText => Running ? "Running" : "Ready";
    /// <summary>All Apps row button: bring a running app to the front, else open it.</summary>
    public string ActionText => Running ? "Focus" : "Open";
    public bool IsFolder => App.IsFolder;

    public override string ToString() => $"{Name}, {StateText}";
}

public sealed class ChatLine
{
    public required string Text { get; init; }
    public required bool FromUser { get; init; }

    public override string ToString() => (FromUser ? "You: " : "Assistant: ") + Text;
}

/// <summary>
/// All panel state and behaviour. Data is fetched in parallel; a failing source degrades only its
/// own tab (§36 "Fetch independent modules in parallel"). Windows apps keep working whatever
/// happens here.
/// </summary>
public sealed class WorkspaceController : ObservableObject, IDisposable
{
    private readonly IAgentPipe _pipe;
    private readonly WorkspaceApi _api;
    private readonly WindowTracker _windows;
    private readonly SessionStateFile _stateFile;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _heartbeat;
    private readonly DispatcherTimer _slowPoll;
    private readonly DispatcherTimer _windowPoll;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _aiSession = Guid.NewGuid().ToString("N");
    private readonly HashSet<string> _seenAlerts = new(StringComparer.Ordinal);
    private bool _alertsLoadedOnce;
    /// <summary>Alerts made by the panel itself (e.g. "panel restored"): shown with the backend's, kept for this run.</summary>
    private readonly List<AlertItem> _localAlerts = [];
    private List<AlertItem> _remoteAlerts = [];
    private List<PublishedApp> _apps = [];
    private bool _loading;

    public WorkspaceController(IAgentPipe pipe, WorkspaceApi api, WindowTracker windows, SessionStateFile stateFile, Dispatcher ui)
    {
        _pipe = pipe;
        _api = api;
        _windows = windows;
        _stateFile = stateFile;
        _ui = ui;
        _windows.WindowsChanged += () => _ui.BeginInvoke(RefreshWindows);
        _windows.ForegroundLeftPanel += () => _ui.BeginInvoke(() => ClickedAway?.Invoke());

        _heartbeat = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(15) };
        _heartbeat.Tick += async (_, _) => await HeartbeatAsync();
        _slowPoll = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(60) };
        _slowPoll.Tick += async (_, _) => await PollAsync();
        _windowPoll = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(2) };
        _windowPoll.Tick += (_, _) =>
        {
            RefreshWindows();
            UpdateSeamless();
            TsplusPanelHider.Instance.Apply(); // TSPlus may (re)start its panel after us
        };
    }

    /// <summary>Backend client for the Phase 2 surfaces (security, users, files, assistance).</summary>
    public WorkspaceApi Api => _api;

    // ------------------------------------------------------------------ bindable state

    public ObservableCollection<PublishedAppVm> PublishedApps { get; } = [];
    public ObservableCollection<RunningAppVm> RunningApps { get; } = [];
    public ObservableCollection<AlertItem> Alerts { get; } = [];
    public ObservableCollection<BackupPoint> BackupHistory { get; } = [];
    public ObservableCollection<ChatLine> Chat { get; } = [];

    private WorkspaceContext? _context;
    public WorkspaceContext? Context
    {
        get => _context;
        private set
        {
            if (Set(ref _context, value))
            {
                Raise(nameof(BrandName)); Raise(nameof(UserName)); Raise(nameof(IsAdmin)); Raise(nameof(SupportOrganization));
                Raise(nameof(SupportContact)); Raise(nameof(LaunchModeText)); Raise(nameof(LoginName)); Raise(nameof(ServerName)); Raise(nameof(RailItems));
            }
        }
    }

    public string BrandName => Context?.Brand.Name ?? "CloudOrc";
    public string UserName => Context?.User.DisplayName ?? Environment.UserName;

    /// <summary>The Windows login name of the signed-in user (what the user types to sign in).</summary>
    public string LoginName => string.IsNullOrWhiteSpace(Context?.User.Username) ? Environment.UserName : Context!.User.Username!;
    public bool IsAdmin => Context?.User.IsCustomerAdmin == true;
    public string SupportOrganization => Context?.Brand.SupportOrganization ?? "CloudOrc Support";
    public string LaunchModeText => (Context?.LaunchMode ?? WorkspaceLaunchModes.MinimalPanel).Replace('_', ' ');
    public IReadOnlyList<string> RailItems => Context?.RailItems is { Count: > 0 } r ? r : ["apps", "backup", "files", "ai", "support", "alerts"];

    public string SupportContact
    {
        get
        {
            var b = Context?.Brand;
            if (b is null) return string.Empty;
            return string.Join("   ", new[] { b.SupportPhone, b.SupportEmail }.Where(s => !string.IsNullOrWhiteSpace(s)));
        }
    }

    private ImageSource? _logo;
    public ImageSource? Logo { get => _logo; private set => Set(ref _logo, value); }

    private string _connection = "Connecting…";
    public string ConnectionText { get => _connection; private set => Set(ref _connection, value); }

    /// <summary>connected | degraded | offline | connecting</summary>
    private string _connectionState = "connecting";
    public string ConnectionState { get => _connectionState; private set { if (Set(ref _connectionState, value)) Raise(nameof(CanRaiseTicket)); } }

    private bool _categoriesFailed;

    /// <summary>A ticket can be sent only while CloudOrc answers; otherwise Support shows a friendly notice, not an empty form.</summary>
    public bool CanRaiseTicket => ConnectionState == "connected" && !_categoriesFailed;

    private string? _banner;
    public string? Banner { get => _banner; private set { if (Set(ref _banner, value)) Raise(nameof(HasBanner)); } }
    public bool HasBanner => !string.IsNullOrWhiteSpace(Banner);

    private string _agentVersion = "-";
    public string AgentVersion { get => _agentVersion; private set => Set(ref _agentVersion, value); }

    private DateTimeOffset? _lastContact;
    public string LastContactText => TimeText.Ago(_lastContact);

    public int SessionId => SessionActions.CurrentSessionId;
    public string PanelVersion => AppInfo.Version;
    public string ServerName => Context?.Server?.Name ?? Environment.MachineName;

    private Capabilities? _caps;
    public Capabilities? Caps { get => _caps; private set => Set(ref _caps, value); }

    private BackupStatus? _backup;
    public BackupStatus? Backup
    {
        get => _backup;
        private set { if (Set(ref _backup, value)) { Raise(nameof(BackupHeadline)); Raise(nameof(BackupDetail)); Raise(nameof(BackupTone)); Raise(nameof(CanRunBackup)); } }
    }

    public bool CanRunBackup => Backup?.CanRun == true && !Backup.Running;

    public string BackupHeadline => Backup?.State switch
    {
        "PROTECTED" => "Protected",
        "STALE" => "Backup is old",
        "UNVERIFIED" => "Not verified yet",
        "NO_BACKUP_YET" => "No backup yet",
        "ATTENTION" => "Needs attention",
        "PAUSED" => "Backups paused",
        "NOT_CONFIGURED" => "Backup not set up",
        null => "Checking…",
        var s => s
    };

    public string BackupDetail
    {
        get
        {
            if (Backup is null) return string.Empty;
            if (Backup.Running) return "A backup is running now. You can keep working.";
            if (Backup.State == "NOT_CONFIGURED") return "Backup is not configured for this workspace. Contact your administrator.";
            return Backup.LastVerifiedAt is { } at
                ? $"Last verified backup: {TimeText.Ago(at)} ({at.ToLocalTime():dd MMM, HH:mm})"
                : "No verified backup point yet.";
        }
    }

    /// <summary>ok | warn | bad | neutral</summary>
    public string BackupTone => Backup?.State switch
    {
        "PROTECTED" => "ok",
        "STALE" or "UNVERIFIED" or "NO_BACKUP_YET" or "PAUSED" => "warn",
        "ATTENTION" => "bad",
        _ => "neutral"
    };

    private int _unread;
    public int UnreadAlerts { get => _unread; private set { if (Set(ref _unread, value)) Raise(nameof(HasUnread)); } }
    public bool HasUnread => UnreadAlerts > 0;

    private bool _busy;
    public bool Busy { get => _busy; private set => Set(ref _busy, value); }

    public bool HasPublishedApps => PublishedApps.Count > 0;
    /// <summary>Launcher users with nothing assigned see a hint instead of an empty Apps tab.</summary>
    public bool ShowNoAppsHint => IsSeamless && !HasPublishedApps;

    private bool _seamless = SessionActions.IsSeamlessSession() || TsplusPanelHider.Instance.HasPanelWindow();
    /// <summary>
    /// RemoteApp / seamless session (TSPlus .connect "Remote App", .rdp RemoteApp, HTML5 RemoteApp): the
    /// user has no remote desktop, taskbar or Start menu, so this panel is their launcher — published apps
    /// and folders are shown with Open, the TSPlus floating panel is replaced, and the panel cannot be
    /// closed for the session. In a full desktop session the Apps tab shows only what is running.
    /// </summary>
    public bool IsSeamless { get => _seamless; private set { if (Set(ref _seamless, value)) { Raise(nameof(ShowLauncher)); Raise(nameof(AppsHeader)); Raise(nameof(AppsTip)); Raise(nameof(CanHideForSession)); Raise(nameof(ShowNoAppsHint)); UpdateTsplusHiding(); } } }
    public bool ShowLauncher => IsSeamless;
    public string AppsHeader => IsSeamless ? "YOUR APPS" : "RUNNING NOW";
    public string AppsTip => IsSeamless
        ? "Tip: these apps open as windows on your own PC — Alt+Tab shows them together with your PC's apps."
        : "Tip: Alt+Tab opens the CloudOrc app switcher. In a windowed RDP client Alt+Tab stays on your own PC.";
    public bool CanHideForSession => !IsSeamless;

    /// <summary>Developer preview (Debug builds, --preview-launcher): show "Your Apps" in a desktop session.</summary>
    public static bool PreviewLauncher { get; set; }

#if DEBUG
    /// <summary>Developer preview (--demo-apps): programs installed on this machine as "Available apps". Never in Release.</summary>
    public static bool PreviewApps { get; set; }

    private static IEnumerable<PublishedApp> DemoApps()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        (string Name, string[] Paths)[] candidates =
        [
            ("Chrome", [Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"), Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe")]),
            ("VS Code", [Path.Combine(local, @"Programs\Microsoft VS Code\Code.exe"), Path.Combine(pf, @"Microsoft VS Code\Code.exe")]),
            ("Edge", [Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"), Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe")]),
            ("Notepad", [Path.Combine(win, @"System32\notepad.exe")]),
            ("Paint", [Path.Combine(win, @"System32\mspaint.exe")]),
            ("Calculator", [Path.Combine(win, @"System32\calc.exe")]),
        ];
        foreach (var (name, paths) in candidates)
        {
            var exe = paths.FirstOrDefault(File.Exists);
            if (exe is not null) yield return new PublishedApp { Id = "demo:" + name, Name = name, ExePath = exe };
        }
    }
#endif

    private bool? _floatingPanelSeat; // TSPlus seat setting, read once

    private void UpdateSeamless()
    {
        _floatingPanelSeat ??= TsplusAppSource.IsFloatingPanelSeat();
        IsSeamless = PreviewLauncher || _floatingPanelSeat == true || SessionActions.IsSeamlessSession() || TsplusPanelHider.Instance.HasPanelWindow();
    }

    /// <summary>Decide launcher (left) vs desktop (right) before the window is first shown - no right-then-left jump.</summary>
    public void DetectLauncherMode() => UpdateSeamless();

    /// <summary>
    /// Hide the TSPlus floating panel when the admin asked for it, or automatically in a seamless session —
    /// but only once this panel actually has apps to offer, so a user is never left with no way to open one.
    /// </summary>
    private string? _lastHidingDecision;

    /// <summary>How long CloudOrc may be unreachable in a running session before the TSPlus panel takes over.</summary>
    public static readonly TimeSpan StepAsideAfter = TimeSpan.FromSeconds(45);

    private DateTime? _problemSince;
    private DateTime? _agentDownSince; // the local CloudOrc agent (token, policy) does not answer the pipe
    private bool _firstLoadDone;
    private bool _stepAside;
    private bool _cacheLoaded;

    /// <summary>
    /// Never two panels (owner rule 2 Dec 2026): when CloudOrc works, ONLY this panel (TSPlus panel hidden);
    /// when there is a problem (backend / agent not reachable, not enrolled), ONLY the TSPlus panel - this
    /// panel steps aside and comes back by itself when the connection is back. At sign-in a failure steps aside
    /// at once; in a running session after <see cref="StepAsideAfter"/> so a short network blip does not flip panels.
    /// </summary>
    public bool StepAside
    {
        get => _stepAside;
        private set
        {
            if (!Set(ref _stepAside, value)) return;
            Log.Write(value
                ? "CloudOrc not reachable: panel steps aside, TSPlus panel shown."
                : "CloudOrc reachable: panel shown, TSPlus panel hidden.");
        }
    }

    private bool ComputeStepAside()
    {
        if (PreviewLauncher) return false;
        if (!_cacheLoaded) return _stepAside; // decide only once the last session's context is read
        // Owner rule (8 Dec 2026): the TSPlus panel only for a REAL problem. A slow or unreachable CloudOrc
        // backend / agent at sign-in or later is not one while this panel can still launch the user's apps
        // (last session's context or the TSPlus-published apps, read locally): it stays, shows the offline
        // banner and recovers by itself on the next heartbeat. Crash, hang, kill switch and "workspace
        // disabled" still bring the TSPlus panel back (App.xaml.cs, Watch).
        if (Context is not null || HasPublishedApps) return false;
        // Nothing at all to offer (first sign-in, no apps known): wait for CloudOrc, step aside if it fails.
        if (!_firstLoadDone) return true;
        return ConnectionState != "connected";
    }

    private void UpdateTsplusHiding()
    {
        StepAside = ComputeStepAside();
        var ctx = Context;
        // Decide only once the app list is known: deciding before it would show the TSPlus panel for a moment.
        if (!_appsKnown) return;
        // No context yet (first sign-in, CloudOrc not answered): this panel already lists the user's TSPlus
        // apps, so it replaces the TSPlus panel; a later "disabled" answer exits and restores it.
        var hide = !StepAside
            && (ctx is null
                ? IsSeamless && HasPublishedApps
                : ctx.WorkspaceEnabled && (ctx.HideTsplusPanel || (IsSeamless && HasPublishedApps)))
            && !_fallbackKeepTsplus && !PreviewLauncher;
        var decision = $"launcherMode={IsSeamless} apps={PublishedApps.Count} hideTsplus={hide}" + (_fallbackKeepTsplus ? " (fallback switch: TSPlus panel kept)" : string.Empty);
        if (decision != _lastHidingDecision)
        {
            _lastHidingDecision = decision;
            Log.Write($"Panel mode: {decision}" + (IsSeamless && !HasPublishedApps ? " (TSPlus panel kept: no apps to offer)" : string.Empty));
        }

        TsplusPanelHider.Instance.SetEnabled(hide);
    }
    public bool HasRunningApps => RunningApps.Count > 0;
    public string RunningAppsLabel => RunningApps.Count == 1 ? "1 App" : $"{RunningApps.Count} Apps";
    public bool HasAlerts => Alerts.Count > 0;

    /// <summary>A new alert to show once as a popup (never takes focus); it stays in the Alerts list.</summary>
    public event Action<AlertItem>? NewAlert;

    /// <summary>The workspace is not enabled for this user/server: the panel should not show.</summary>
    public event Action<string>? WorkspaceUnavailable;

    /// <summary>Short non-modal message ("Ticket SUP-123 created").</summary>
    public event Action<string>? Toast;
    /// <summary>Another window (or the desktop) became foreground: the user clicked outside the panel.</summary>
    public event Action? ClickedAway;

    /// <summary>CloudOrc asked this panel to restart (workspace.ui.restart).</summary>
    public event Action? RestartRequested;

    // ------------------------------------------------------------------ lifecycle

    public async Task StartAsync(bool startedByWatch, bool force)
    {
        // Launcher (RemoteApp / Floating Panel) session? Decide now: the TSPlus panel must be hidden right away.
        UpdateSeamless();

        // 1) Cached apps first: instant and works offline.
        var cached = LocalCache.Load();
        if (cached?.Context is not null) Context = cached.Context;
        _cacheLoaded = true;
        SetApps(cached?.Apps); // includes the TSPlus-published apps even with no cache and no backend


        RefreshWindows();
        _windowPoll.Start();
        _heartbeat.Start();
        _slowPoll.Start();
        _stateFile.Write(WorkspaceSessionState.StateRunning);
        await HeartbeatAsync();

        // 2) Live data.
        var ok = await LoadAllAsync();
        if (ok && Context is { } ctx && !ctx.WorkspaceEnabled && !force)
        {
            WorkspaceUnavailable?.Invoke("disabled");
            return;
        }

        // Only CloudOrc Windows users (seats) get the panel: any other account on the server exits quietly.
        if (ok && Context?.ReasonCode == "WORKSPACE_SEAT_NOT_FOUND" && !force)
        {
            WorkspaceUnavailable?.Invoke("not a CloudOrc Windows user");
            return;
        }

        // DIRECT_APP: open the single published app at logon (never on a Watch restart: it is already open).
        if (ok && !startedByWatch && Context?.LaunchMode == WorkspaceLaunchModes.DirectApp)
        {
            var apps = _apps.Where(a => !a.IsFolder).ToList();
            if (apps.Count == 1 && !RunningApps.Any(r => r.PublishedAppId == apps[0].Id))
            {
                Launch(apps[0]);
            }
        }
    }

    public async Task<bool> LoadAllAsync()
    {
        if (_loading) return false;
        _loading = true;
        var ct = _cts.Token;
        try
        {
            try
            {
                var ctx = await _api.GetContextAsync(ct);
                Context = ctx;
                UpdateTsplusHiding();
                SetConnection("connected", "Connected");
                Banner = ctx.ReasonCode == "WORKSPACE_SEAT_NOT_FOUND"
                    ? "This Windows user is not linked to a CloudOrc workspace yet. Apps and support are limited."
                    : null;
                _ = LoadLogoAsync(ctx.Brand.LogoUrl);
            }
            catch (WorkspaceApiException ex)
            {
                _firstLoadDone = true;
                HandleOffline(ex);
                return false;
            }

            _firstLoadDone = true;
            UpdateTsplusHiding();
            await Task.WhenAll(LoadAppsAsync(), LoadCapsAsync(), LoadBackupAsync(), LoadAlertsAsync());
            // Only CloudOrc-published apps are cached; TSPlus apps are re-read from AppControl.ini every start.
            LocalCache.Save(Context, _apps.Where(a => !a.Id.StartsWith(TsplusAppSource.IdPrefix, StringComparison.Ordinal)).ToList());
            return true;
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task PollAsync()
    {
        if (ConnectionState != "connected")
        {
            await LoadAllAsync();
            return;
        }

        await Task.WhenAll(LoadAlertsAsync(), LoadBackupAsync());
    }

    private async Task HeartbeatAsync()
    {
        _stateFile.Write(WorkspaceSessionState.StateRunning);
        var hello = await _pipe.SendAsync(new WorkspacePipeRequest { Action = WorkspaceProtocol.ActionHeartbeat, UiVersion = AppInfo.Version, State = WorkspaceSessionState.StateRunning }, _cts.Token);
        if (hello is null)
        {
            _agentDownSince ??= DateTime.UtcNow;
            if (ConnectionState == "connected") SetConnection("degraded", "Agent offline");
            AgentVersion = "-";
            UpdateTsplusHiding();
            return;
        }

        if (_agentDownSince is not null)
        {
            _agentDownSince = null;
            UpdateTsplusHiding();
        }

        AgentVersion = hello.AgentVersion ?? "-";
        switch (hello.Command)
        {
            case WorkspacePanelCommands.Refresh:
                Log.Write("Policy refresh requested by CloudOrc.");
                _ = LoadAllAsync();
                break;
            case WorkspacePanelCommands.Restart:
                Log.Write("Restart requested by CloudOrc.");
                _stateFile.Write(WorkspaceSessionState.StateRestarting);
                RestartRequested?.Invoke();
                return;
        }

        _lastContact = hello.LastContactAt;
        Raise(nameof(LastContactText));
        if (ConnectionState is "offline" or "degraded") _ = LoadAllAsync();
    }

    /// <summary>CloudOrc (or the agent) cannot be reached - not a normal API error. The 15 s heartbeat retries and recovers.</summary>
    private static bool IsUnreachable(WorkspaceApiException ex) =>
        ex.Code is WorkspaceReasonCodes.BackendUnavailable or WorkspaceReasonCodes.AgentOffline or WorkspaceReasonCodes.AgentNotEnrolled;

    private void HandleOffline(WorkspaceApiException ex)
    {
        Log.Write($"Backend unavailable: {ex.Code} {ex.Message}");
        var text = ex.Code switch
        {
            WorkspaceReasonCodes.AgentOffline => "CloudOrc agent is not running. Your apps keep working.",
            WorkspaceReasonCodes.AgentNotEnrolled => "This server is not connected to CloudOrc yet.",
            _ => "CloudOrc is not reachable right now. Your apps keep working."
        };
        SetConnection("offline", ex.Code == WorkspaceReasonCodes.AgentOffline ? "Agent offline" : "Offline");
        Banner = text;
    }

    private void SetConnection(string state, string text)
    {
        if (state == "connected")
        {
            _problemSince = null;
        }
        else
        {
            _problemSince ??= DateTime.UtcNow;
        }

        ConnectionState = state;
        ConnectionText = text;
        UpdateTsplusHiding();
    }

    private async Task LoadLogoAsync(string? url)
    {
        var bytes = await _api.TryDownloadAsync(url, _cts.Token);
        if (bytes is null) return;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = new MemoryStream(bytes);
            img.DecodePixelHeight = 64;
            img.EndInit();
            img.Freeze();
            Logo = img;
        }
        catch (Exception ex)
        {
            Log.Write($"logo decode failed: {ex.Message}");
        }
    }

    private async Task LoadAppsAsync()
    {
        try
        {
            var r = await _api.GetAppsAsync(_cts.Token);
            SetApps(r.Apps);
        }
        catch (WorkspaceApiException ex) { Log.Write($"apps: {ex.Code}"); }
    }

    private async Task LoadCapsAsync()
    {
        try { Caps = await _api.GetCapabilitiesAsync(_cts.Token); }
        catch (WorkspaceApiException ex) { Log.Write($"capabilities: {ex.Code}"); }
    }

    public async Task LoadBackupAsync()
    {
        try
        {
            var b = await _api.GetBackupAsync(_cts.Token);
            Backup = b;
            BackupHistory.Clear();
            foreach (var p in b.History) BackupHistory.Add(p);
        }
        catch (WorkspaceApiException ex) { Log.Write($"backup: {ex.Code}"); if (IsUnreachable(ex)) HandleOffline(ex); }
    }

    public async Task LoadAlertsAsync()
    {
        try
        {
            var r = await _api.GetAlertsAsync(_cts.Token);
            _remoteAlerts = r.Items.ToList();
            ShowAlerts();
            // Popup each NEW unread alert once, never repeated (§36, §45). At sign-in only critical ones pop up:
            // older unread alerts wait quietly in the Alerts list instead of a burst of popups.
            var first = !_alertsLoadedOnce;
            _alertsLoadedOnce = true;
            foreach (var a in r.Items.Where(a => !a.Read).OrderBy(a => a.CreatedAt ?? DateTimeOffset.MinValue))
            {
                if (_seenAlerts.Add(a.Id) && (!first || a.IsCritical)) NewAlert?.Invoke(a);
            }
        }
        catch (WorkspaceApiException ex) { Log.Write($"alerts: {ex.Code}"); if (IsUnreachable(ex)) HandleOffline(ex); }
    }

    /// <summary>Adds an alert made by the panel itself, pops it up and keeps it in the Alerts list.</summary>
    public void AddLocalAlert(AlertItem alert)
    {
        _localAlerts.Insert(0, alert);
        _seenAlerts.Add(alert.Id);
        ShowAlerts();
        NewAlert?.Invoke(alert);
    }

    private void ShowAlerts()
    {
        Alerts.Clear();
        foreach (var a in _localAlerts.Concat(_remoteAlerts).OrderByDescending(a => a.CreatedAt ?? DateTimeOffset.MinValue)) Alerts.Add(a);
        UnreadAlerts = Alerts.Count(a => !a.Read);
        Raise(nameof(HasAlerts));
    }

    /// <summary>
    /// The user's apps = what TSPlus publishes to them on this server (same list as the TSPlus panel,
    /// read locally, works offline) plus any CloudOrc-published apps the backend adds; duplicates
    /// (same executable + arguments) appear once.
    /// </summary>
    private bool _appsKnown;

    private void SetApps(List<PublishedApp>? apps)
    {
        _appsKnown = true;
        var merged = new List<PublishedApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // TSPlus apps always come fresh from AppControl.ini. A cache written by an older panel also holds the
        // TSPlus entries of the LAST session; merging those showed apps the user no longer has (e.g. 3 Tally)
        // until CloudOrc's answer replaced the list a moment later.
        var backendApps = (apps ?? []).Where(a => !(a.Id ?? string.Empty).StartsWith(TsplusAppSource.IdPrefix, StringComparison.Ordinal));
        foreach (var a in TsplusAppSource.ForCurrentUser().Concat(backendApps))
        {
            if (seen.Add($"{a.ExePath}|{a.StartupPath}|{a.Arguments}")) merged.Add(a);
        }

#if DEBUG
        if (PreviewApps) merged.AddRange(DemoApps().Where(a => seen.Add($"{a.ExePath}|{a.StartupPath}|{a.Arguments}")));
#endif
        _apps = merged;
        RebuildPublished();
    }

    private void RebuildPublished()
    {
        var running = new HashSet<string>(RunningApps.Where(r => r.PublishedAppId is not null).Select(r => r.PublishedAppId!), StringComparer.Ordinal);
        var active = RunningApps.FirstOrDefault(r => r.IsActive)?.PublishedAppId;
        PublishedApps.Clear();
        foreach (var a in _apps)
        {
            PublishedApps.Add(new PublishedAppVm { App = a, Icon = IconCache.ForTile(a.ExePath, a.IsFolder), Running = running.Contains(a.Id), Active = a.Id == active });
        }

        Raise(nameof(HasPublishedApps));
        Raise(nameof(ShowNoAppsHint));
        UpdateTsplusHiding();
    }

    /// <summary>Rebuilds "Running now" from the real windows (never optimistic state, §44).</summary>
    public void RefreshWindows()
    {
        try
        {
            var groups = WindowGrouping.Group(_windows.Enumerate(), _apps);
            var before = string.Join("|", RunningApps.Select(r => $"{r.Key}:{string.Join(",", r.Windows.Select(w => $"{w.Handle}{w.State}{w.Title}"))}"));
            var after = string.Join("|", groups.Select(g => $"{g.Key}:{string.Join(",", g.Windows.Select(w => $"{w.Handle}{StateText(w.State)}{WindowGrouping.InstanceTitle(w.Title, g.Name)}"))}"));
            if (before == after) return;

            var expanded = new HashSet<string>(RunningApps.Where(r => r.Expanded).Select(r => r.Key));
            RunningApps.Clear();
            foreach (var g in groups)
            {
                var icon = IconCache.For(g.ExePath);
                RunningApps.Add(new RunningAppVm
                {
                    Key = g.Key,
                    Name = g.Name,
                    PublishedAppId = g.PublishedAppId,
                    Icon = icon,
                    Expanded = expanded.Contains(g.Key),
                    CanOpenNew = CanOpenAnother(g.PublishedAppId, g.Windows.Count),
                    Windows = new ObservableCollection<WindowVm>(g.Windows.Select(w => new WindowVm
                    {
                        Handle = w.Handle,
                        Title = WindowGrouping.InstanceTitle(w.Title, g.Name),
                        State = StateText(w.State),
                        Icon = icon,
                        AppName = g.Name,
                        PublishedAppId = g.PublishedAppId,
                        ExePath = w.ExePath ?? g.ExePath,
                        CanOpenNew = CanOpenAnother(g.PublishedAppId, g.Windows.Count)
                    }))
                });
            }

            Raise(nameof(HasRunningApps));
            Raise(nameof(RunningAppsLabel));
            RebuildPublished();
        }
        catch (Exception ex)
        {
            Log.Error("refresh windows", ex);
        }
    }

    /// <summary>Another instance is allowed for a published (non-folder) app below its instance limit.</summary>
    private bool CanOpenAnother(string? publishedAppId, int open)
    {
        if (publishedAppId is null) return false;
        var app = _apps.FirstOrDefault(a => a.Id == publishedAppId);
        return app is not null && !app.IsFolder && (app.MaxInstances is not { } max || open < max);
    }

    /// <summary>"..." → Open new window: false when there is nothing to start, or the app's instance limit is reached.</summary>
    public bool CanOpenNewWindow(WindowVm w, out bool limitReached)
    {
        limitReached = false;
        if (FindPublishedApp(w.PublishedAppId) is { } app)
        {
            limitReached = !app.IsFolder && !w.CanOpenNew;
            return true;
        }

        return !string.IsNullOrWhiteSpace(w.ExePath) && System.IO.File.Exists(w.ExePath);
    }

    /// <summary>Starts another window of the app: a published app goes through the normal launch (audit, limits),
    /// any other app (e.g. Explorer) is started again from its own executable.</summary>
    public void OpenNewWindow(WindowVm w)
    {
        if (FindPublishedApp(w.PublishedAppId) is { } app)
        {
            Launch(app);
            return;
        }

        if (string.IsNullOrWhiteSpace(w.ExePath)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(w.ExePath) { UseShellExecute = true });
            Toast?.Invoke($"Opening {w.AppName}…");
        }
        catch (Exception ex)
        {
            Log.Write($"open new window: {ex.GetType().Name}");
            Toast?.Invoke($"Could not open a new {w.AppName} window.");
        }
    }

    public PublishedApp? FindPublishedApp(string? id) => id is null ? null : _apps.FirstOrDefault(a => a.Id == id);

    private static string StateText(WindowState2 s) => s switch
    {
        WindowState2.Active => "Active",
        WindowState2.Minimized => "Minimized",
        _ => "Running"
    };

    // ------------------------------------------------------------------ actions

    public void Launch(PublishedApp app)
    {
        if (!AppLauncher.TryLaunch(app, out var error))
        {
            Toast?.Invoke(error ?? "Could not start the application.");
            return;
        }

        Toast?.Invoke($"Opening {app.Name}…");
        if (app.Id.StartsWith(TsplusAppSource.IdPrefix, StringComparison.Ordinal)) return; // TSPlus entry: not in the CloudOrc catalogue
        _ = Task.Run(async () =>
        {
            try { await _api.AppLaunchedAsync(app.Id, CancellationToken.None); }
            catch (WorkspaceApiException ex) { Log.Write($"launch audit: {ex.Code}"); }
        });
    }

    public void FocusWindow(IntPtr h)
    {
        if (!WindowTracker.Focus(h)) Toast?.Invoke("That window is no longer open.");
        RefreshWindows();
    }

    public void MinimizeWindow(IntPtr h)
    {
        WindowTracker.Minimize(h);
        RefreshWindows();
    }

    public void CloseWindow(IntPtr h) => CloseWindows([h]);

    /// <summary>Asks each window to close (WM_CLOSE, the same as its own X), then refreshes Running Now.</summary>
    public void CloseWindows(IReadOnlyList<IntPtr> handles)
    {
        foreach (var h in handles) WindowTracker.RequestClose(h);
        _ui.BeginInvoke(DispatcherPriority.Background, new Action(RefreshWindows));
        // A window that asked "Save changes?" is still open: refresh again once the app has had time to close.
        _ = Task.Delay(TimeSpan.FromSeconds(1.5)).ContinueWith(_ => _ui.BeginInvoke(DispatcherPriority.Background, new Action(RefreshWindows)), TaskScheduler.Default);
    }

    public async Task RunBackupAsync()
    {
        if (Busy) return;
        Busy = true;
        try
        {
            await _api.RunBackupAsync(_cts.Token);
            Toast?.Invoke("Backup started. You can keep working.");
            await LoadBackupAsync();
        }
        catch (WorkspaceApiException ex)
        {
            Toast?.Invoke(ex.Message);
        }
        finally
        {
            Busy = false;
        }
    }

    public async Task MarkAllAlertsReadAsync()
    {
        try
        {
            foreach (var a in _localAlerts) a.Read = true; // the panel's own alerts: read even while offline
            ShowAlerts();
            await _api.MarkAlertsReadAsync([], _cts.Token);
            await LoadAlertsAsync();
        }
        catch (WorkspaceApiException ex) { Toast?.Invoke(ex.Message); }
    }

    private SupportCategories? _categories;

    /// <summary>Central ticket category catalog (same as the customer portal); cached per panel run.</summary>
    public async Task<SupportCategories?> GetSupportCategoriesAsync()
    {
        if (_categories is not null) return _categories;
        try { _categories = await _api.GetSupportCategoriesAsync(_cts.Token); }
        catch (WorkspaceApiException ex) { Log.Write($"support categories: {ex.Code}"); }
        var failed = _categories is null || _categories.Categories.Count == 0;
        if (failed != _categoriesFailed) { _categoriesFailed = failed; Raise(nameof(CanRaiseTicket)); }
        return _categories;
    }

    public async Task<string?> CreateTicketAsync(string subject, string description, string priority, string? category = null, string? subcategory = null)
    {
        if (Busy) return null;
        Busy = true;
        try
        {
            var active = RunningApps.FirstOrDefault(r => r.Windows.Any(w => w.State == "Active"))?.Name;
            var result = await _api.CreateTicketAsync(new
            {
                subject,
                description,
                priority,
                category,
                subcategory,
                context = new { activeApp = active, agentState = ConnectionText, panelVersion = AppInfo.Version }
            }, _cts.Token);
            return result.TicketId ?? "created";
        }
        catch (WorkspaceApiException ex)
        {
            // CloudOrc went away while sending: the Support page switches to the "not reachable" notice.
            if (IsUnreachable(ex)) HandleOffline(ex);
            else Toast?.Invoke(ex.Message);
            return null;
        }
        finally
        {
            Busy = false;
        }
    }

    public async Task AskAiAsync(string question)
    {
        if (string.IsNullOrWhiteSpace(question) || Busy) return;
        Chat.Add(new ChatLine { Text = question.Trim(), FromUser = true });
        Busy = true;
        try
        {
            var answer = await _api.AskAiAsync(question.Trim(), _aiSession, _cts.Token);
            Chat.Add(new ChatLine { Text = answer.Answer, FromUser = false });
        }
        catch (WorkspaceApiException ex)
        {
            Chat.Add(new ChatLine { Text = ex.Message, FromUser = false });
        }
        finally
        {
            Busy = false;
        }
    }

    public async Task SavePreferencesAsync(object patch)
    {
        try
        {
            var prefs = await _api.SavePreferencesAsync(patch, _cts.Token);
            if (Context is not null) Context.Preferences = prefs;
        }
        catch (WorkspaceApiException ex)
        {
            Log.Write($"preferences: {ex.Code}");
        }
    }

    public void MarkUserExit() => _stateFile.Write(WorkspaceSessionState.StateUserExit);

    public void MarkDisabled() => _stateFile.Write(WorkspaceSessionState.StateDisabled);

    public void MarkFallback() => _stateFile.Write(WorkspaceSessionState.StateFallback);

    private bool _fallbackKeepTsplus;

    /// <summary>Fallback switch "TSPlus panel never hidden": applied now and on every later policy change.</summary>
    public void SetFallbackKeepTsplus(bool keep)
    {
        if (_fallbackKeepTsplus == keep) return;
        _fallbackKeepTsplus = keep;
        if (keep) TsplusPanelHider.Instance.SetEnabled(false);
        UpdateTsplusHiding();
    }

    public void Dispose()
    {
        TsplusPanelHider.Instance.RestoreAll();
        _cts.Cancel();
        _heartbeat.Stop();
        _slowPoll.Stop();
        _windowPoll.Stop();
        _windows.Dispose();
        _api.Dispose();
    }
}
