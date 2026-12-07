using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CloudOrc.TallyConnector.Tally;

/// <summary>Why the connector cannot read Tally right now (sent in the heartbeat, shown in the portal).</summary>
public static class TallyIssues
{
    /// <summary>No Tally window of the customer's Windows user(s) is open on this server.</summary>
    public const string NotOpen = "TALLY_NOT_OPEN";

    /// <summary>The customer's Tally is open but listens on no port (Connectivity "TallyPrime acts as" = None).</summary>
    public const string PortOff = "TALLY_PORT_OFF";

    /// <summary>The customer's Tally could not open its port because another user's Tally already uses it.</summary>
    public const string PortUsedByOther = "TALLY_PORT_USED_BY_OTHER_USER";

    /// <summary>Tally did not answer on its port (single-machine install, or the answer was not Tally's).</summary>
    public const string NotReachable = "TALLY_NOT_REACHABLE";
}

public sealed record TallyProcessInfo(int ProcessId, string? UserName);

/// <summary>Result of one discovery: the port to use (when found) or the reason it was not found.</summary>
public sealed record TallyDiscovery(int? Port, string? Issue, string? User);

/// <summary>Reads the machine: Tally processes with their session user, and listening TCP ports with their process.</summary>
public interface ITallyHostProbe
{
    IReadOnlyList<TallyProcessInfo> TallyProcesses();

    /// <summary>Listening IPv4 TCP port → owning process id.</summary>
    IReadOnlyDictionary<int, int> ListeningPorts();
}

/// <summary>
/// Hosted (TSplus / RDS) servers run one Tally per customer, each in the customer's own Windows session and
/// each needing its own HTTP port. The connector service runs as SYSTEM, so it finds the Tally process(es)
/// of the customer's Windows user(s) and the port they listen on - no admin password, no fixed port.
/// </summary>
public sealed class TallyPortDiscovery(ITallyHostProbe probe)
{
    public static string NormalizeUser(string? user)
    {
        var u = (user ?? "").Trim();
        var slash = u.LastIndexOf('\\');
        if (slash >= 0) u = u[(slash + 1)..];
        var at = u.IndexOf('@');
        if (at > 0) u = u[..at];
        return u.ToLowerInvariant();
    }

    public static IReadOnlyList<string> ParseUsers(string? list) =>
        (list ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeUser).Where(u => u.Length > 0).Distinct(StringComparer.Ordinal).ToList();

    public TallyDiscovery Discover(IReadOnlyCollection<string> users, int preferredPort)
    {
        var wanted = users.Select(NormalizeUser).Where(u => u.Length > 0).ToHashSet(StringComparer.Ordinal);
        return Resolve(wanted, probe.TallyProcesses(), probe.ListeningPorts(), preferredPort);
    }

    internal static TallyDiscovery Resolve(IReadOnlySet<string> users, IReadOnlyList<TallyProcessInfo> processes, IReadOnlyDictionary<int, int> listeners, int preferredPort)
    {
        var mine = processes.Where(p => users.Contains(NormalizeUser(p.UserName))).ToList();
        if (mine.Count == 0)
        {
            return new TallyDiscovery(null, TallyIssues.NotOpen, null);
        }

        var pids = mine.Select(p => p.ProcessId).ToHashSet();
        var ports = listeners.Where(kv => pids.Contains(kv.Value)).Select(kv => kv.Key).OrderBy(p => p).ToList();
        if (ports.Count > 0)
        {
            var port = ports.Contains(preferredPort) ? preferredPort : ports[0];
            var owner = mine.First(p => listeners.TryGetValue(port, out var pid) && pid == p.ProcessId);
            return new TallyDiscovery(port, null, NormalizeUser(owner.UserName));
        }

        // Open, but no port: is the port it would use held by somebody else's Tally?
        var others = processes.Where(p => !pids.Contains(p.ProcessId)).Select(p => p.ProcessId).ToHashSet();
        var blocked = listeners.TryGetValue(preferredPort, out var holder) && others.Contains(holder);
        return new TallyDiscovery(null, blocked ? TallyIssues.PortUsedByOther : TallyIssues.PortOff, NormalizeUser(mine[0].UserName));
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsTallyHostProbe : ITallyHostProbe
{
    public IReadOnlyList<TallyProcessInfo> TallyProcesses()
    {
        var list = new List<TallyProcessInfo>();
        foreach (var p in Process.GetProcessesByName("tally"))
        {
            using (p)
            {
                try
                {
                    list.Add(new TallyProcessInfo(p.Id, SessionUser(p.SessionId)));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // exited meanwhile
                }
            }
        }

        return list;
    }

    public IReadOnlyDictionary<int, int> ListeningPorts()
    {
        var result = new Dictionary<int, int>();
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
        for (var attempt = 0; attempt < 3 && size > 0; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var rc = GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
                if (rc == ErrorInsufficientBuffer)
                {
                    continue;
                }

                if (rc != 0)
                {
                    return result;
                }

                var count = Marshal.ReadInt32(buffer);
                var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
                for (var i = 0; i < count; i++)
                {
                    var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(buffer + 4 + (i * rowSize));
                    var port = ((int)(row.LocalPort & 0xFF) << 8) | (int)((row.LocalPort >> 8) & 0xFF);
                    result.TryAdd(port, (int)row.OwningPid);
                }

                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return result;
    }

    private static string? SessionUser(int sessionId)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WtsUserName, out var buffer, out _) || buffer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private const int AfInet = 2;
    private const int TcpTableOwnerPidListener = 3;
    private const uint ErrorInsufficientBuffer = 122;
    private const int WtsUserName = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr hServer, int sessionId, int wtsInfoClass, out IntPtr ppBuffer, out int pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr pMemory);
}
