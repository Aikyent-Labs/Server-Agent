using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>A TCP port in LISTEN state and the process that owns it.</summary>
public readonly record struct ListeningPort(int Port, int ProcessId, string ProcessName);

/// <summary>Source of listening TCP ports (the real one reads the Windows TCP table; tests inject a list).</summary>
public interface IListeningPortSource
{
    IReadOnlyList<ListeningPort> GetListeningPorts();
}

/// <summary>
/// Spec §3 rule 4: the agent only calls a port that is configured (Tally:AllowedPorts) or that a running Tally
/// process is listening on right now. So even a valid, signed command can never be used to talk to the
/// remote-management port (5985), the remote-session port (3389), SSH (22) or any other local service. The discovered list is cached for a few seconds;
/// an unknown port triggers one fresh read before it is refused (a user just started Tally on a new port).
/// </summary>
public sealed class TallyPortAllowlist
{
    private readonly IListeningPortSource _source;
    private readonly TimeProvider _time;
    private readonly ILogger<TallyPortAllowlist> _logger;
    private readonly HashSet<int> _configured;
    private readonly HashSet<string> _processNames;
    private readonly bool _allowDiscovered;
    private readonly TimeSpan _cacheFor;
    private readonly Lock _gate = new();
    private IReadOnlyDictionary<int, ListeningPort> _discovered = new Dictionary<int, ListeningPort>();
    private DateTimeOffset _discoveredAt = DateTimeOffset.MinValue;
    private string? _loggedAllowlist;

    public TallyPortAllowlist(IOptions<TallyGatewayOptions> options, IListeningPortSource source, TimeProvider time, ILogger<TallyPortAllowlist> logger)
    {
        var o = options.Value;
        _source = source;
        _time = time;
        _logger = logger;
        _configured = [.. (o.AllowedPorts ?? []).Where(p => p is >= 1024 and <= 65535)];
        _processNames = new HashSet<string>(o.ProcessNames ?? [], StringComparer.OrdinalIgnoreCase);
        _allowDiscovered = o.AllowDiscoveredTallyPorts;
        _cacheFor = TimeSpan.FromSeconds(Math.Clamp(o.PortDiscoveryCacheSeconds, 1, 300));
    }

    /// <summary>Ports from Tally:AllowedPorts (valid range only).</summary>
    public IReadOnlyCollection<int> ConfiguredPorts => _configured;

    public bool IsAllowed(int port)
    {
        if (port is < 1024 or > 65535)
        {
            return false;
        }

        if (_configured.Contains(port))
        {
            return true;
        }

        if (!_allowDiscovered)
        {
            return false;
        }

        if (Discovered(forceRefresh: false).ContainsKey(port))
        {
            return true;
        }

        // Not in the cached list: Tally may have started a moment ago. One fresh read, then decide.
        return Discovered(forceRefresh: true).ContainsKey(port);
    }

    /// <summary>Configured ∪ discovered ports, as text (logged on start and whenever it changes).</summary>
    public string Describe()
    {
        lock (_gate)
        {
            return DescribeLocked();
        }
    }

    private string DescribeLocked()
    {
        var configured = string.Join(",", _configured.OrderBy(p => p));
        var discovered = string.Join(",", _discovered.Values.OrderBy(p => p.Port).Select(p => $"{p.Port}({p.ProcessName}#{p.ProcessId})"));
        return $"configured=[{configured}] discovered=[{(_allowDiscovered ? discovered : "off")}]";
    }

    private void LogIfChanged()
    {
        var text = DescribeLocked();
        if (string.Equals(text, _loggedAllowlist, StringComparison.Ordinal))
        {
            return;
        }

        _logger.LogInformation(_loggedAllowlist is null ? "Tally port allowlist: {Allowlist}" : "Tally port allowlist changed: {Allowlist}", text);
        _loggedAllowlist = text;
    }

    /// <summary>Tally listen ports right now (port → owner), for inventory / diagnostics.</summary>
    public IReadOnlyDictionary<int, ListeningPort> Discovered(bool forceRefresh)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (!forceRefresh && now - _discoveredAt < _cacheFor)
            {
                return _discovered;
            }

            // A forced refresh is still rate-limited (1 s) so a burst of bad ports cannot spin the TCP table.
            if (forceRefresh && now - _discoveredAt < TimeSpan.FromSeconds(1))
            {
                return _discovered;
            }

            try
            {
                _discovered = _source.GetListeningPorts()
                    .Where(p => _processNames.Contains(p.ProcessName))
                    .GroupBy(p => p.Port)
                    .ToDictionary(g => g.Key, g => g.First());
            }
            catch (Exception ex)
            {
                // Fail closed for discovered ports; configured ports keep working.
                _logger.LogWarning(ex, "Could not read the TCP listener table; only configured Tally ports are allowed.");
                _discovered = new Dictionary<int, ListeningPort>();
            }

            _discoveredAt = now;
            LogIfChanged();
            return _discovered;
        }
    }
}

/// <summary>
/// Windows TCP table (GetExtendedTcpTable, TCP_TABLE_OWNER_PID_LISTENER) - no netstat, no PowerShell.
/// IPv4 only: Tally's HTTP server listens on IPv4 and the gateway only calls 127.0.0.1.
/// </summary>
public sealed class WindowsListeningPortSource : IListeningPortSource
{
    private const int AfInet = 2;
    private const int TcpTableOwnerPidListener = 3;
    private const int ErrorInsufficientBuffer = 122;

    public IReadOnlyList<ListeningPort> GetListeningPorts()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var size = 0;
        var result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
        if (result != 0 && result != ErrorInsufficientBuffer)
        {
            throw new Win32Exception((int)result);
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                result = GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
                if (result == ErrorInsufficientBuffer)
                {
                    continue; // the table grew between the two calls
                }

                if (result != 0)
                {
                    throw new Win32Exception((int)result);
                }

                return Read(buffer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        throw new Win32Exception(ErrorInsufficientBuffer);
    }

    private static List<ListeningPort> Read(IntPtr buffer)
    {
        var count = Marshal.ReadInt32(buffer);
        var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
        var rowPtr = buffer + sizeof(int);
        var names = new Dictionary<int, string>();
        var list = new List<ListeningPort>(count);
        for (var i = 0; i < count; i++)
        {
            var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr + (i * rowSize));
            var port = ((int)(row.LocalPort & 0xFF) << 8) | (int)((row.LocalPort >> 8) & 0xFF);
            var pid = (int)row.OwningPid;
            if (!names.TryGetValue(pid, out var name))
            {
                name = ProcessName(pid);
                names[pid] = name;
            }

            list.Add(new ListeningPort(port, pid, name));
        }

        return list;
    }

    private static string ProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return string.Empty; // exited, or not visible
        }
    }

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
}
