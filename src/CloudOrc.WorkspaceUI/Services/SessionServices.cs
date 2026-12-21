using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudOrc.Agent.Contracts.Workspace;

namespace CloudOrc.WorkspaceUI.Services;

/// <summary>Launches a published app inside this user session (the app list itself is server-authorized).</summary>
public static class AppLauncher
{
    public static bool TryLaunch(PublishedApp app, out string? error)
    {
        error = null;
        try
        {
            ProcessStartInfo psi;
            if (app.IsFolder && TsplusAppSource.IsFolderLauncher(app.ExePath) && File.Exists(app.ExePath))
            {
                // TSPlus folder entry: open it exactly like TSPlus does (its folder launcher + cmdline).
                // explorer.exe is blocked for Floating Panel seats, so it must not be used here.
                psi = new ProcessStartInfo(app.ExePath)
                {
                    UseShellExecute = true,
                    Arguments = app.Arguments ?? string.Empty,
                    WorkingDirectory = !string.IsNullOrWhiteSpace(app.StartupPath) && Directory.Exists(app.StartupPath)
                        ? app.StartupPath
                        : Path.GetDirectoryName(app.ExePath) ?? string.Empty,
                };
            }
            else if (app.IsFolder)
            {
                var folder = string.IsNullOrWhiteSpace(app.StartupPath) ? app.ExePath : app.StartupPath;
                psi = new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true };
            }
            else
            {
                if (!File.Exists(app.ExePath))
                {
                    error = $"{app.Name} is not installed on this server.";
                    return false;
                }

                psi = new ProcessStartInfo(app.ExePath)
                {
                    UseShellExecute = true,
                    Arguments = app.Arguments ?? string.Empty,
                    WorkingDirectory = !string.IsNullOrWhiteSpace(app.StartupPath) && Directory.Exists(app.StartupPath)
                        ? app.StartupPath
                        : Path.GetDirectoryName(app.ExePath) ?? string.Empty
                };
            }

            using var p = Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"launch {app.Name}", ex);
            error = $"{app.Name} could not be started.";
            return false;
        }
    }
}

/// <summary>Shell icons for executables / folders (cached; frozen so any thread can use them).</summary>
public static class IconCache
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? For(string? path, bool folder = false)
    {
        var key = folder ? "<folder>" : path ?? string.Empty;
        if (string.IsNullOrWhiteSpace(key)) return null;
        lock (Cache)
        {
            if (Cache.TryGetValue(key, out var hit)) return hit;
        }

        ImageSource? img = null;
        try
        {
            var info = new SHFILEINFO();
            var flags = SHGFI_ICON | SHGFI_LARGEICON;
            uint attrs = 0;
            var target = path ?? string.Empty;
            if (folder || !File.Exists(target))
            {
                flags |= SHGFI_USEFILEATTRIBUTES;
                attrs = folder ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
                target = folder ? "folder" : Path.GetFileName(target);
            }

            if (SHGetFileInfo(target, attrs, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags) != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                img = src;
                DestroyIcon(info.hIcon);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"icon for {key}: {ex.Message}");
        }

        lock (Cache)
        {
            Cache[key] = img;
        }

        return img;
    }

    private static readonly Dictionary<string, ImageSource?> LargeCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A sharp 48 px icon for the app tiles (the shell's "large" icon is only 32 px and looks blurry
    /// when scaled up). Folders use the shell's folder icon. Falls back to <see cref="For"/>.
    /// </summary>
    public static ImageSource? ForTile(string? path, bool folder = false)
    {
        var key = folder ? "<folder>" : path ?? string.Empty;
        if (string.IsNullOrWhiteSpace(key)) return null;
        lock (LargeCache)
        {
            if (LargeCache.TryGetValue(key, out var hit)) return hit;
        }

        ImageSource? img = null;
        try
        {
            var file = folder ? Path.Combine(Environment.SystemDirectory, "shell32.dll") : path!;
            var index = folder ? 3 : 0; // shell32.dll #3 = folder
            if (folder || File.Exists(file))
            {
                var icons = new IntPtr[1];
                var ids = new uint[1];
                if (PrivateExtractIcons(file, index, 48, 48, icons, ids, 1, 0) > 0 && icons[0] != IntPtr.Zero)
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    img = src;
                    DestroyIcon(icons[0]);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"tile icon for {key}: {ex.Message}");
        }

        img ??= For(path, folder);
        lock (LargeCache)
        {
            LargeCache[key] = img;
        }

        return img;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string szFileName, int nIconIndex, int cxIcon, int cyIcon,
        IntPtr[] phicon, uint[] piconid, uint nIcons, uint flags);

    private const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0, SHGFI_USEFILEATTRIBUTES = 0x10;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint attrs, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);
}

/// <summary>Remote session actions available to the user (RW-09: sign-out is separate from disconnect).</summary>
public static class SessionActions
{
    public static int CurrentSessionId => Process.GetCurrentProcess().SessionId;

    /// <summary>
    /// True in a RemoteApp (seamless) session: Windows runs its RemoteApp shell (rdpinit.exe / rdpshell.exe)
    /// in place of a desktop. That is how TSPlus ".connect" Remote App clients, .rdp files in RemoteApp
    /// mode and HTML5 RemoteApp sessions arrive; a full desktop session never has these.
    /// </summary>
    public static bool IsSeamlessSession()
    {
        var session = CurrentSessionId;
        foreach (var name in SeamlessShellProcesses)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    if (p.SessionId == session) return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// RemoteApp shell (rdpinit/rdpshell) or the TSPlus floating panel running in the session: either way
    /// the user works from a launcher panel instead of a desktop (TSPlus .connect Remote App, HTML5 web
    /// sessions, Floating Panel seats), so this panel takes over that role.
    /// </summary>
    private static readonly string[] SeamlessShellProcesses = ["rdpinit", "rdpshell", "floatingpanel"];

    /// <summary>
    /// True when the signed-in Windows account is a member of the server's local Administrators group
    /// (server admin, domain admin, CloudOrc support). The panel is for the customer's Windows users only
    /// (handoff §24 "end-user mode", §28 "not a full infrastructure console"), so it never shows here.
    /// Reads the raw token groups: under UAC the Administrators group is "deny-only", which
    /// WindowsIdentity.Groups / IsInRole leave out.
    /// </summary>
    public static bool IsServerAdministrator()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var admins = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null);
            GetTokenInformation(identity.Token, 2 /* TokenGroups */, IntPtr.Zero, 0, out var size);
            if (size <= 0) return false;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(identity.Token, 2, buffer, size, out _)) return false;
                var count = Marshal.ReadInt32(buffer);
                var entrySize = IntPtr.Size * 2; // SID_AND_ATTRIBUTES: PSID + DWORD (padded)
                var first = buffer + IntPtr.Size; // GroupCount is followed by the (aligned) array
                for (var i = 0; i < count; i++)
                {
                    var sidPtr = Marshal.ReadIntPtr(first + i * entrySize);
                    if (new System.Security.Principal.SecurityIdentifier(sidPtr) == admins) return true;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"admin check failed: {ex.Message}");
        }

        return false;
    }

    /// <summary>
    /// True when the signed-in account is a CloudOrc customer seat: it belongs to a local seat access group
    /// ("CC_&lt;customer&gt;_&lt;seat&gt;", created by provisioning). Some software (Busy) needs its users in the
    /// Administrators group; those customer users still get the panel (2026-12-19). Real server admins
    /// (Administrator, PORTAL_ADMIN*) have no CC_ group, so they still never get it.
    /// </summary>
    public static bool IsCustomerSeatUser()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            GetTokenInformation(identity.Token, 2 /* TokenGroups */, IntPtr.Zero, 0, out var size);
            if (size <= 0) return false;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(identity.Token, 2, buffer, size, out _)) return false;
                var count = Marshal.ReadInt32(buffer);
                var entrySize = IntPtr.Size * 2;
                var first = buffer + IntPtr.Size;
                for (var i = 0; i < count; i++)
                {
                    var sidPtr = Marshal.ReadIntPtr(first + i * entrySize);
                    try
                    {
                        var name = new System.Security.Principal.SecurityIdentifier(sidPtr)
                            .Translate(typeof(System.Security.Principal.NTAccount)).Value;
                        var bare = name.Contains('\\') ? name[(name.LastIndexOf('\\') + 1)..] : name;
                        if (bare.StartsWith("CC_", StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch
                    {
                        // unmapped SID (logon SID, capability): not a seat group
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"seat group check failed: {ex.Message}");
        }

        return false;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returnLength);

    /// <summary>Disconnect keeps every app running; the user can reconnect later.</summary>
    public static bool Disconnect() => WTSDisconnectSession(IntPtr.Zero, -1, false);

    /// <summary>Sign out closes the user's apps (unsaved work may be lost — the UI warns first).</summary>
    public static bool SignOut() => ExitWindowsEx(0 /* EWX_LOGOFF */, 0);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSDisconnectSession(IntPtr hServer, int sessionId, bool wait);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ExitWindowsEx(uint flags, uint reason);
}

/// <summary>
/// Heartbeat/state file the Watch reads (%ProgramData%\CloudOrc\Workspace\sessions\session-N.json).
/// Tells the Watch whether the panel is running, or deliberately not running (disabled / user exit).
/// </summary>
public sealed class SessionStateFile(int sessionId, string username)
{
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    public void Write(string state)
    {
        try
        {
            Directory.CreateDirectory(WorkspaceSessionState.Directory);
            var doc = new WorkspaceSessionState
            {
                SessionId = sessionId,
                ProcessId = Environment.ProcessId,
                Username = username,
                Version = AppInfo.Version,
                State = state,
                HeartbeatAt = DateTimeOffset.UtcNow,
                StartedAt = _startedAt
            };
            // Overwrite in place (users may modify only files they own; no rename needed).
            File.WriteAllText(WorkspaceSessionState.PathFor(sessionId), JsonSerializer.Serialize(doc, WorkspaceProtocol.JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Write($"state file: {ex.Message}");
        }
    }
}

/// <summary>
/// Did this panel start because the previous one in this session stopped unexpectedly (crash, hang kill,
/// self-restart)? Read from the session state file BEFORE this run overwrites it.
/// </summary>
public static class PanelRecovery
{
    /// <summary>How recent the old panel's last heartbeat must be: a fresh sign-in hours later is not a recovery.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    public static WorkspaceSessionState? ReadPrevious(int sessionId)
    {
        try
        {
            var path = WorkspaceSessionState.PathFor(sessionId);
            return File.Exists(path) ? JsonSerializer.Deserialize<WorkspaceSessionState>(File.ReadAllText(path), WorkspaceProtocol.JsonOptions) : null;
        }
        catch (Exception ex)
        {
            Log.Write($"previous state: {ex.Message}");
            return null;
        }
    }

    public static bool WasRecovered(WorkspaceSessionState? previous, string username, int currentPid, DateTimeOffset now, Func<int, bool> isAlive)
    {
        if (previous is null || previous.ProcessId == currentPid) return false;
        if (!string.Equals(previous.Username, username, StringComparison.OrdinalIgnoreCase)) return false;
        // A user exit, disabled or fallback state means the old panel was closed on purpose.
        if (previous.State is not (WorkspaceSessionState.StateRunning or WorkspaceSessionState.StateRestarting)) return false;
        if (now - previous.HeartbeatAt > Window) return false;
        return !isAlive(previous.ProcessId);
    }

    public static bool IsAlive(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}

/// <summary>Non-secret per-user cache so the panel can show apps immediately and while offline.</summary>
public static class LocalCache
{
    private static readonly string FilePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudOrc", "WorkspaceUI", "cache.json");

    public sealed class Snapshot
    {
        public WorkspaceContext? Context { get; set; }
        public List<PublishedApp> Apps { get; set; } = [];
        public DateTimeOffset SavedAt { get; set; }
    }

    public static Snapshot? Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(FilePath)) : null;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(WorkspaceContext? context, List<PublishedApp> apps)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(new Snapshot { Context = context, Apps = apps, SavedAt = DateTimeOffset.UtcNow }));
        }
        catch
        {
            // best effort
        }
    }
}
