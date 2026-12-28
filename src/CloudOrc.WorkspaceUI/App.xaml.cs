using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CloudOrc.Agent.Contracts.Workspace;
using CloudOrc.WorkspaceUI.Services;
using CloudOrc.WorkspaceUI.Ui;

namespace CloudOrc.WorkspaceUI;

/// <summary>
/// Entry point. One panel per Windows session (Local\ mutex). Any unhandled error logs and exits
/// with code 1 so CloudOrc Watch restarts the panel with backoff; the user's apps are never
/// affected (handoff §31, §48).
///
/// Arguments: --started-by=watch (restart; skips DIRECT_APP auto-launch), --force (show even if the
/// workspace is not enabled for this server — support/testing), --pipe=NAME (test pipe).
/// </summary>
public partial class App : Application
{
    private Mutex? _mutex;
    private WorkspaceController? _controller;
    private AssistanceManager? _assistance;
    private FallbackGuard? _fallback;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Log.Prune();

        // One-shot from CloudOrc Watch after a crash loop: only make the TSPlus panel visible again, no UI.
        if (e.Args.Any(a => a.Equals("--recover-tsplus", StringComparison.OrdinalIgnoreCase)))
        {
            try { TsplusPanelHider.Instance.RecoverOrphans(); } catch (Exception ex) { Log.Error("tsplus recover (watch)", ex); }
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Crash("domain", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => { Log.Error("unobserved task", args.Exception); args.SetObserved(); };

        var startedByWatch = e.Args.Any(a => a.Equals("--started-by=watch", StringComparison.OrdinalIgnoreCase));
        var force = e.Args.Any(a => a.Equals("--force", StringComparison.OrdinalIgnoreCase));
#if DEBUG
        // Developer preview of the RemoteApp launcher ("Your Apps") on a desktop session. Never in Release.
        WorkspaceController.PreviewLauncher = e.Args.Any(a => a.Equals("--preview-launcher", StringComparison.OrdinalIgnoreCase));
        WorkspaceController.PreviewApps = e.Args.Any(a => a.Equals("--demo-apps", StringComparison.OrdinalIgnoreCase));
#endif
        var pipeName = e.Args.FirstOrDefault(a => a.StartsWith("--pipe=", StringComparison.OrdinalIgnoreCase))?.Split('=', 2)[1]
                       ?? WorkspaceProtocol.PipeName;

        // Self-restart: wait for the previous instance to exit before taking the session mutex.
        var waitPidArg = e.Args.FirstOrDefault(a => a.StartsWith("--wait-pid=", StringComparison.OrdinalIgnoreCase));
        if (waitPidArg is not null && int.TryParse(waitPidArg.Split('=', 2)[1], out var waitPid))
        {
            try { System.Diagnostics.Process.GetProcessById(waitPid).WaitForExit(15000); }
            catch (ArgumentException) { /* already gone */ }
        }

        var selfRestart = e.Args.Any(a => a.Equals("--started-by=restart", StringComparison.OrdinalIgnoreCase));
        startedByWatch |= selfRestart;
        var openArg = e.Args.FirstOrDefault(a => a.StartsWith("--open", StringComparison.OrdinalIgnoreCase));
        _mutex = new Mutex(true, @"Local\CloudOrc.WorkspaceUI", out var createdNew);
        if (!createdNew)
        {
            // A Start-menu / desktop shortcut (or "--open=apps") asks the running panel to open.
            var snapArg = e.Args.FirstOrDefault(a => a.StartsWith("--snapshot=", StringComparison.OrdinalIgnoreCase));
            if (snapArg is not null)
            {
                PanelCommand.SendToRunningPanel("snapshot:" + snapArg.Split('=', 2)[1]);
            }
            else if (openArg is not null)
            {
                var tab = openArg.Contains('=') ? openArg.Split('=', 2)[1] : "apps";
                Log.Write($"Forwarding open request '{tab}' to the running panel.");
                PanelCommand.SendToRunningPanel("open:" + tab);
            }
            else
            {
                Log.Write("Another panel is already running in this session; exiting.");
            }

            Shutdown(0);
            return;
        }

        // The panel is for the customer's Windows users only. Server administrators (local Administrators
        // group: Administrator, domain/support admins) never get it; --force still opens it for support/testing.
        // Exception: a customer seat (CC_ seat group) that was put in Administrators because its software needs it
        // (Busy) still gets the panel.
        if (!force && SessionActions.IsServerAdministrator() && !SessionActions.IsCustomerSeatUser())
        {
            Log.Write($"WorkspaceUI not shown: '{Environment.UserName}' is a server administrator (panel is for customer users only).");
            new SessionStateFile(SessionActions.CurrentSessionId, Environment.UserName).Write(WorkspaceSessionState.StateDisabled);
            Shutdown(0);
            return;
        }

        if (SystemParameters.HighContrast) ApplyHighContrast();

        // A previous panel that was killed may have left the TSPlus panel transparent: put it back
        // first; the current policy re-applies within seconds if hiding is still wanted.
        try { TsplusPanelHider.Instance.RecoverOrphans(); } catch (Exception ex) { Log.Error("tsplus recover", ex); }

        // Fallback switch (CloudOrc team or a server administrator): this user gets the default
        // Windows / TSPlus experience - do not show at all. Local files, works with no agent or internet.
        var fallback = WorkspaceFallback.ForUser(Environment.UserName);
        if (fallback.PanelOff && !force)
        {
            Log.Write($"WorkspaceUI not shown: fallback switch ({fallback.Source}: {fallback.Reason ?? "no reason given"}).");
            new SessionStateFile(SessionActions.CurrentSessionId, Environment.UserName).Write(WorkspaceSessionState.StateFallback);
            Shutdown(0);
            return;
        }

        // Hide the TSPlus panel before anything else (the user must never see it come up first), using what
        // this user had last time. The live policy confirms it within a second or turns it back on.
        if (!fallback.HideTsplusOff) TryHideTsplusEarly();

        var sessionId = SessionActions.CurrentSessionId;
        Log.Write($"WorkspaceUI {AppInfo.Version} starting in session {sessionId} (startedByWatch={startedByWatch}, force={force}).");
        // Read BEFORE this run overwrites the state file: did the previous panel stop unexpectedly?
        var recovered = selfRestart || PanelRecovery.WasRecovered(PanelRecovery.ReadPrevious(sessionId), Environment.UserName,
            Environment.ProcessId, DateTimeOffset.UtcNow, PanelRecovery.IsAlive);
#if DEBUG
        recovered |= e.Args.Any(a => a.Equals("--demo-alert", StringComparison.OrdinalIgnoreCase)); // developer preview of the popup
#endif

        var pipe = new AgentPipeClient(pipeName);
        var api = new WorkspaceApi(pipe);
        var controller = new WorkspaceController(pipe, api, new WindowTracker(), new SessionStateFile(sessionId, Environment.UserName), Dispatcher);
        _controller = controller;

        var shell = new ShellWindow(controller);
        controller.DetectLauncherMode(); // left (Floating Panel / RemoteApp) or right (desktop) BEFORE the first Show
        controller.WorkspaceUnavailable += reason =>
        {
            Log.Write($"Workspace panel not enabled for this user/server ({reason}); exiting quietly.");
            controller.MarkDisabled();
            shell.CloseForApp();
            Shutdown(0);
        };
        controller.RestartRequested += () => Dispatcher.BeginInvoke(() => RestartSelf(shell));
        // Never two panels: without a cached context (first sign-in) wait for CloudOrc's answer - the window
        // comes up when it is reachable, otherwise the TSPlus panel stays (see WorkspaceController.StepAside).
        // First sign-in with apps known locally (TSPlus-published): show at once, CloudOrc answers later.
        var initialShow = LocalCache.Load()?.Context is not null || force || HasLocalApps();
        // Server sign-in MFA on for this account: the code screen comes first, the panel only after it (the panel
        // used to show and then vanish behind the code screen a second later).
        if (!force && MfaGateWait.InMfaList(Environment.UserName))
        {
            MfaGateWait.Holding = true;
            Log.Write("Two-step verification is on for this account: the panel waits for the code screen.");
            var user = Environment.UserName;
            _ = Task.Run(() => MfaGateWait.WaitAsync(user, sessionId)).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
            {
                MfaGateWait.Holding = false;
                shell.ShowAfterMfa(initialShow);
            }));
        }
        else if (initialShow) shell.Show();
        if (!initialShow) Log.Write("No cached workspace context and no apps: panel waits for CloudOrc before showing.");

        _fallback = new FallbackGuard(Environment.UserName, Dispatcher);
        _fallback.AltTabChanged += (on, why) => shell.SetAltTabEnabled(on, why);
        _fallback.KeepTsplusChanged += controller.SetFallbackKeepTsplus;
        _fallback.PanelOff += d =>
        {
            if (force) return; // support / testing session started with --force
            Log.Write($"Fallback switch turned the panel off ({d.Source}: {d.Reason ?? "no reason given"}); default Windows / TSPlus experience restored.");
            controller.MarkFallback();
            shell.SetAltTabEnabled(false, "fallback switch");
            try { TsplusPanelHider.Instance.RestoreAll(); } catch (Exception ex) { Log.Error("tsplus restore (fallback)", ex); }
            shell.CloseForApp();
            Shutdown(0);
        };
        _fallback.Start();
        _assistance = new AssistanceManager(api, Dispatcher);
        shell.AttachAssistance(_assistance);
        _ = controller.StartAsync(startedByWatch, force);

        if (recovered)
        {
            Log.Write("Panel restored after the previous one stopped: telling the user.");
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => controller.AddLocalAlert(new AlertItem
            {
                Id = "local:panel-restored:" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Type = Ui.AlertTypes.PanelRestored,
                Severity = "success",
                Title = "CloudOrc panel restored",
                Message = "The CloudOrc panel restarted automatically and is now running. Your Windows session and applications were not interrupted.",
                CreatedAt = DateTimeOffset.Now
            }));
        }
    }

    /// <summary>
    /// Launcher session (RemoteApp / Floating Panel) with apps from TSPlus: start hiding at once when the last
    /// known policy hid it (or on the very first run, before anything is cached). Never leaves the user without
    /// a launcher: if the live policy says otherwise, or the panel exits, the TSPlus panel comes back.
    /// </summary>
    private static void TryHideTsplusEarly()
    {
        try
        {
            if (!SessionActions.IsSeamlessSession()) return;
            var ctx = LocalCache.Load()?.Context;
            var hadHiding = ctx is null || (ctx.WorkspaceEnabled && (ctx.HideTsplusPanel || TsplusAppSource.ForCurrentUser().Count > 0));
            if (ctx is null && TsplusAppSource.ForCurrentUser().Count == 0) return;
            if (!hadHiding) return;
            Log.Write("Launcher session: hiding the TSPlus panel from the start.");
            TsplusPanelHider.Instance.SetEnabled(true);
        }
        catch (Exception ex)
        {
            Log.Error("early tsplus hide", ex);
        }
    }

    private static bool HasLocalApps()
    {
        try { return TsplusAppSource.ForCurrentUser().Count > 0; }
        catch (Exception ex) { Log.Error("local apps", ex); return false; }
    }

    /// <summary>Clean self-restart (workspace.ui.restart): start the new instance, then exit; the apps are untouched.</summary>
    private void RestartSelf(ShellWindow shell)
    {
        try
        {
            var exe = Environment.ProcessPath!;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, $"--started-by=restart --wait-pid={Environment.ProcessId}") { UseShellExecute = false });
            Log.Write("Restarting panel on CloudOrc request.");
        }
        catch (Exception ex)
        {
            // Could not start the new instance: exit non-zero so the Watch restarts us instead.
            Log.Error("self-restart", ex);
            Environment.Exit(1);
        }

        shell.CloseForApp();
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _fallback?.Dispose();
            _assistance?.Dispose();
            _controller?.Dispose();
            _mutex?.ReleaseMutex();
        }
        catch
        {
            // ignore during shutdown
        }

        Log.Write($"WorkspaceUI exiting with code {e.ApplicationExitCode}.");
        base.OnExit(e);
    }

    private readonly Queue<DateTime> _uiErrors = new();

    /// <summary>
    /// One failed UI handler (a timer tick, a click) must not end the panel and bring the TSPlus panel back:
    /// log it and keep running. Only a burst (5 in a minute = the UI is really broken) ends it; Watch restarts it.
    /// </summary>
    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        var now = DateTime.UtcNow;
        _uiErrors.Enqueue(now);
        while (_uiErrors.Count > 0 && now - _uiErrors.Peek() > TimeSpan.FromMinutes(1)) _uiErrors.Dequeue();
        if (_uiErrors.Count >= 5)
        {
            Crash("dispatcher (repeated)", e.Exception);
            return;
        }

        Log.Error("ui handler (panel keeps running)", e.Exception);
    }

    private static void Crash(string where, Exception? ex)
    {
        Log.Write($"FATAL ({where}): {ex}");
        // Never leave the user without the TSPlus panel because ours crashed.
        try { TsplusPanelHider.Instance.RestoreAll(); } catch { /* best effort */ }
        // Exit non-zero without a dialog: Watch restarts us with bounded backoff (§48).
        Environment.Exit(1);
    }

    /// <summary>High Contrast: use the system palette instead of the brand palette (accessibility).</summary>
    private void ApplyHighContrast()
    {
        Resources["RailBg"] = SystemColors.WindowBrush;
        Resources["RailFg"] = SystemColors.WindowTextBrush;
        Resources["RailHover"] = SystemColors.HighlightBrush;
        Resources["RailSelected"] = SystemColors.HighlightBrush;
        Resources["RailSelectedFg"] = SystemColors.HighlightTextBrush;
        Resources["RailBorder"] = SystemColors.WindowTextBrush;
        Resources["ControlBorder"] = SystemColors.WindowTextBrush;
        Resources["AccentBorder"] = SystemColors.HighlightBrush;
        Resources["Idle"] = SystemColors.GrayTextBrush;
        Resources["RailDivider"] = SystemColors.WindowTextBrush;
        Resources["RailLogo"] = SystemColors.WindowTextBrush;
        Resources["RailDanger"] = SystemColors.WindowTextBrush;
        Resources["PanelBorder"] = SystemColors.WindowTextBrush;
        Resources["GroupBg"] = SystemColors.WindowBrush;
        Resources["CardBg"] = SystemColors.WindowBrush;
        Resources["HeaderBg"] = SystemColors.WindowBrush;
        Resources["TileBorder"] = SystemColors.WindowTextBrush;
        Resources["ActiveBg"] = SystemColors.WindowBrush;
        Resources["ActiveBorder"] = SystemColors.WindowTextBrush;
        Resources["PanelBg"] = SystemColors.WindowBrush;
        Resources["SurfaceBg"] = SystemColors.WindowBrush;
        Resources["Fg"] = SystemColors.WindowTextBrush;
        Resources["Muted"] = SystemColors.GrayTextBrush;
        Resources["Border"] = SystemColors.WindowTextBrush;
        Resources["Accent"] = SystemColors.HighlightBrush;
        Resources["AccentSoft"] = SystemColors.WindowBrush;
        Resources["OkSoft"] = SystemColors.WindowBrush;
        Resources["WarnSoft"] = SystemColors.WindowBrush;
        Resources["BadSoft"] = SystemColors.WindowBrush;
    }
}
