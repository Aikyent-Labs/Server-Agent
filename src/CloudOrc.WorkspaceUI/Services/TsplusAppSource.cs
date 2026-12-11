using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace CloudOrc.WorkspaceUI.Services;

/// <summary>
/// The user's TSPlus-published applications and folders, read from the server's own TSPlus
/// publication (AppControl.ini) — the exact list the TSPlus floating panel shows (handoff §43:
/// "published applications are driven by the existing CloudOrc/TSPlus publishing configuration; the
/// workspace must not create a second application catalog").
///
/// An entry applies to the user when its users= line names them, its groups= line names one of their
/// Windows groups, or all_users=yes. TSPlus' own shell entries (FloatingPanel, Application Panel, Remote
/// Taskbar, Remote Desktop) are left out. Folders are TSPlus folder-launcher entries (folder.exe /
/// CloudeOpenVirtualFolder) and are opened through that same launcher — never explorer.exe, which the
/// Floating Panel lockdown blocks.
/// </summary>
public static class TsplusAppSource
{
    public const string IdPrefix = "tsplus:";

    private static readonly string[] IniCandidates =
    [
        @"C:\Program Files (x86)\TSplus\UserDesktop\files\AppControl.ini",
        @"C:\Program Files\TSplus\UserDesktop\files\AppControl.ini",
    ];

    public static List<PublishedApp> ForCurrentUser()
    {
        try
        {
            var ini = IniCandidates.FirstOrDefault(File.Exists);
            if (ini is null) return [];
            var groups = CurrentUserGroupNames();
            var lines = File.ReadAllLines(ini);
            var apps = ForUser(lines, Environment.UserName, groups, out var skipped);
            var summary = $"TSPlus apps for {Environment.UserName}: {apps.Count} ({string.Join(", ", apps.Select(a => a.Name))})"
                + (skipped.Count > 0 ? $"; skipped: {string.Join("; ", skipped)}" : string.Empty)
                + $"; groups: {string.Join(", ", groups.Select(Bare))}";
            if (summary != _lastSummary)
            {
                _lastSummary = summary;
                Log.Write(summary);
            }

            return apps;
        }
        catch (Exception ex)
        {
            Log.Write($"TSPlus app list could not be read: {ex.Message}");
            return [];
        }
    }

    private static string? _lastSummary;

    /// <summary>Pure: parse AppControl.ini lines and keep the entries this user gets.</summary>
    internal static List<PublishedApp> ForUser(IEnumerable<string> lines, string userName, IReadOnlyCollection<string> userGroups) =>
        ForUser(lines, userName, userGroups, out _);

    /// <summary>As above, plus why each folder / app entry that names a launcher was left out (for the log).</summary>
    internal static List<PublishedApp> ForUser(IEnumerable<string> lines, string userName, IReadOnlyCollection<string> userGroups, out List<string> skipped)
    {
        skipped = [];
        var me = Bare(userName);
        var groups = new HashSet<string>(userGroups.Select(Bare), StringComparer.OrdinalIgnoreCase);
        var result = new List<PublishedApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (section, props) in Sections(lines))
        {
            if (!section.StartsWith("App", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Get(props, "appname");
            var path = Unquote(Get(props, "path"));
            var startup = Unquote(Get(props, "startup"));
            // Some TSPlus versions keep the argument (for a folder: the folder to open) in appcmdline.
            var cmdline = Get(props, "cmdline");
            if (string.IsNullOrWhiteSpace(Unquote(cmdline))) cmdline = Get(props, "appcmdline");
            if (string.IsNullOrWhiteSpace(path) || IsTsplusShell(name, path)) continue;

            var applies = IsYes(Get(props, "all_users"))
                || SplitNames(Get(props, "users")).Any(u => string.Equals(Bare(u), me, StringComparison.OrdinalIgnoreCase))
                || SplitNames(Get(props, "groups")).Any(g => groups.Contains(Bare(g)));
            if (!applies)
            {
                if (IsFolderLauncher(path) || skipped.Count < 12) skipped.Add($"{name} (not assigned: users={Get(props, "users")} groups={Get(props, "groups")})");
                continue;
            }

            var isFolder = IsFolderLauncher(path);
            if (isFolder && string.IsNullOrWhiteSpace(Unquote(cmdline)) && string.IsNullOrWhiteSpace(startup))
            {
                skipped.Add($"{name} (folder without target)");
                continue;
            }
            // Same entry twice = same launcher, arguments, start folder AND name. Every TSPlus folder uses the
            // same launcher (folder.exe) - comparing only path + arguments merged folders that differ by start
            // folder, so the panel showed fewer folders than the TSPlus panel.
            if (!seen.Add($"{path}|{Unquote(cmdline)}|{startup}|{name.Trim()}"))
            {
                skipped.Add($"{name} (duplicate)");
                continue;
            }

            result.Add(new PublishedApp
            {
                Id = IdPrefix + section,
                Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(path) : name.Trim(),
                Type = isFolder ? "folder" : "application",
                ExePath = path,
                StartupPath = startup,
                Arguments = cmdline,
            });
        }

        return result;
    }

    internal static bool IsFolderLauncher(string path)
    {
        var file = Path.GetFileName(path).ToLowerInvariant();
        return file is "folder.exe" or "cloudeopenvirtualfolder.lnk" or "cloudeopenvirtualfolder.cmd" or "cloudeopenvirtualfolder.exe";
    }

    /// <summary>
    /// True when TSPlus gives this user the Floating Panel (a launcher session, no desktop): the user is on the
    /// Floating Panel entry of AppControl.ini (users=, groups= or all_users=yes). Same rule as the backend
    /// (tsplusIniConfig detectSeatSessionModeFromAppControlSections). Read once, before the panel is shown, so it
    /// opens on the correct side straight away.
    /// </summary>
    public static bool IsFloatingPanelSeat()
    {
        try
        {
            var ini = IniCandidates.FirstOrDefault(File.Exists);
            if (ini is null) return false;
            return IsFloatingPanelSeat(File.ReadAllLines(ini), Environment.UserName, CurrentUserGroupNames());
        }
        catch (Exception ex)
        {
            Log.Write($"TSPlus seat mode could not be read: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Process names (no .exe) of the Floating Panel programs this server's TSPlus configuration launches -
    /// e.g. FloatingPanel, or a CloudOrc wrapper such as CloudeFloatingPanel. The TSPlus panel hider hides
    /// those windows whatever the program is called. Shells / script hosts are never returned.
    /// </summary>
    public static IReadOnlyList<string> FloatingPanelProcessNames()
    {
        try
        {
            var ini = IniCandidates.FirstOrDefault(File.Exists);
            return ini is null ? [] : FloatingPanelProcessNames(File.ReadAllLines(ini));
        }
        catch (Exception ex)
        {
            Log.Write($"TSPlus floating panel program could not be read: {ex.Message}");
            return [];
        }
    }

    private static readonly HashSet<string> NeverHide = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "cmd", "powershell", "pwsh", "wscript", "cscript", "rundll32", "svchost", "mstsc", "conhost", "cloudorc.workspaceui",
    };

    /// <summary>Pure: Floating Panel program names from AppControl.ini lines.</summary>
    internal static IReadOnlyList<string> FloatingPanelProcessNames(IEnumerable<string> lines)
    {
        var names = new List<string>();
        foreach (var (section, props) in Sections(lines))
        {
            if (!IsFloatingPanelEntry(section, props)) continue;
            var path = Unquote(Get(props, "path"));
            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(name) || NeverHide.Contains(name)) continue;
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
        }

        return names;
    }

    private static bool IsFloatingPanelEntry(string section, Dictionary<string, string> props)
    {
        var name = Get(props, "appname");
        var file = Path.GetFileName(Unquote(Get(props, "path"))).ToLowerInvariant();
        return (name.Contains("floating", StringComparison.OrdinalIgnoreCase) && name.Contains("panel", StringComparison.OrdinalIgnoreCase))
            || section.Contains("floatingpanel", StringComparison.OrdinalIgnoreCase)
            || file is "floatingpanel.exe" or "floatingpanel.cmd" || file.Contains("cloudefloatingpanel");
    }

    /// <summary>Pure: is the user assigned to a TSPlus Floating Panel entry?</summary>
    internal static bool IsFloatingPanelSeat(IEnumerable<string> lines, string userName, IReadOnlyCollection<string> userGroups)
    {
        var me = Bare(userName);
        var groups = new HashSet<string>(userGroups.Select(Bare), StringComparer.OrdinalIgnoreCase);
        foreach (var (section, props) in Sections(lines))
        {
            if (!IsFloatingPanelEntry(section, props)) continue;
            if (IsYes(Get(props, "all_users"))
                || SplitNames(Get(props, "users")).Any(u => string.Equals(Bare(u), me, StringComparison.OrdinalIgnoreCase))
                || SplitNames(Get(props, "groups")).Any(g => groups.Contains(Bare(g))))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTsplusShell(string name, string path)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("floating") && n.Contains("panel")) return true;
        if (n.Contains("application panel") || n.Contains("remote taskbar") || n.Contains("remote desktop") || n.Contains("full desktop")) return true;
        var file = Path.GetFileName(path).ToLowerInvariant();
        return file is "floatingpanel.exe" or "applicationpanel.exe" or "remotetaskbar.exe" or "mstsc.exe"
            || file.Contains("cloudefloatingpanel") || file == "floatingpanel.cmd";
    }

    private static IEnumerable<(string Section, Dictionary<string, string> Props)> Sections(IEnumerable<string> lines)
    {
        string? current = null;
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';')) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                if (current is not null) yield return (current, props);
                current = line[1..^1].Trim();
                props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }

            var eq = line.IndexOf('=');
            if (current is null || eq <= 0) continue;
            props[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }

        if (current is not null) yield return (current, props);
    }

    private static string Get(Dictionary<string, string> p, string key) => p.TryGetValue(key, out var v) ? v : string.Empty;

    private static string Unquote(string v) => v.Trim().Trim('"').Trim();

    private static bool IsYes(string v) => v.Trim().ToLowerInvariant() is "yes" or "true" or "1";

    private static IEnumerable<string> SplitNames(string line) =>
        line.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Bare(string name)
    {
        var n = (name ?? string.Empty).Trim();
        var i = n.LastIndexOf('\\');
        return (i >= 0 ? n[(i + 1)..] : n).Trim();
    }

    /// <summary>Names of the user's Windows groups (local and domain), including deny-only ones.</summary>
    private static List<string> CurrentUserGroupNames()
    {
        var names = new List<string>();
        using var identity = WindowsIdentity.GetCurrent();
        GetTokenInformation(identity.Token, 2 /* TokenGroups */, IntPtr.Zero, 0, out var size);
        if (size <= 0) return names;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(identity.Token, 2, buffer, size, out _)) return names;
            var count = Marshal.ReadInt32(buffer);
            var entrySize = IntPtr.Size * 2;
            var first = buffer + IntPtr.Size;
            for (var i = 0; i < count; i++)
            {
                try
                {
                    var sid = new SecurityIdentifier(Marshal.ReadIntPtr(first + i * entrySize));
                    names.Add(((NTAccount)sid.Translate(typeof(NTAccount))).Value);
                }
                catch
                {
                    // unresolvable SID (logon SID etc.): not a group name TSPlus can list
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        // The logon token is a snapshot: CloudOrc adds a seat to its folder access groups after sign-in, and
        // TSPlus checks membership live - so do the same (local groups of this account, now).
        // Removals too: a local group the seat was taken OUT of after sign-in stays in the token, so the panel
        // kept showing that group's apps (another subscription's Tally) until the next sign-in. When the live
        // list could be read, it alone decides this machine's groups; other domains (NT AUTHORITY, ...) stay.
        var live = LiveLocalGroups(Environment.UserName);
        if (live.Count > 0)
        {
            var machine = Environment.MachineName;
            names.RemoveAll(n =>
            {
                var slash = n.IndexOf('\\');
                var domain = slash > 0 ? n[..slash] : string.Empty;
                return string.Equals(domain, machine, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(domain, "BUILTIN", StringComparison.OrdinalIgnoreCase);
            });
        }

        foreach (var g in live)
        {
            if (!names.Contains(g, StringComparer.OrdinalIgnoreCase)) names.Add(g);
        }

        return names;
    }

    /// <summary>Local groups the account is in right now (NetUserGetLocalGroups, indirect included). Empty on error.</summary>
    internal static List<string> LiveLocalGroups(string user)
    {
        var result = new List<string>();
        try
        {
            var rc = NetUserGetLocalGroups(null, user, 0, 1 /* LG_INCLUDE_INDIRECT */, out var buf, -1, out var read, out _);
            if (rc != 0 || buf == IntPtr.Zero) return result;
            try
            {
                for (var i = 0; i < read; i++)
                {
                    var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(buf, i * IntPtr.Size));
                    if (!string.IsNullOrWhiteSpace(name)) result.Add(name);
                }
            }
            finally
            {
                NetApiBufferFree(buf);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // not available: token groups only
        }

        return result;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetLocalGroups(string? server, string user, int level, int flags, out IntPtr buf, int prefMaxLen, out int entriesRead, out int totalEntries);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buf);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returnLength);
}
