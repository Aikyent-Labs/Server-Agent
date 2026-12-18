using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.WatchdogAgent.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Win32;

namespace CloudOrc.WatchdogAgent.Provisioning;

/// <summary>
/// Reads the server's state with plain Windows APIs (no PowerShell, no WMI, works on Server 2012 .. 2025):
/// total CPU (GetSystemTimes), memory (GlobalMemoryStatusEx), fixed drives, a running Windows Installer
/// (Global\_MSIExecute), pending reboot (registry) and the status of a few services.
/// </summary>
public sealed class ServerSnapshotCollector(IOptions<WatchdogOptions> options)
{
    private (ulong Idle, ulong Kernel, ulong User)? _lastTimes;

    public ServerSnapshot Collect(DateTimeOffset now)
    {
        var (totalMb, availableMb) = Memory();
        var rebootReasons = RebootPendingReasons();
        var (build, name) = OsVersion();
        return new ServerSnapshot
        {
            MeasuredAt = now,
            CpuPercent = SampleCpu(),
            TotalMemoryMb = totalMb,
            AvailableMemoryMb = availableMb,
            InstallerBusy = InstallerBusy(),
            RebootPending = rebootReasons.Count > 0,
            RebootPendingReasons = rebootReasons.Count > 0 ? rebootReasons : null,
            Drives = Drives(),
            Services = ServiceStates(options.Value.WatchedServices),
            OsBuild = build,
            OsName = name,
        };
    }

    /// <summary>Total CPU % since the previous call (null on the first call).</summary>
    internal double? SampleCpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            return null;
        }

        var current = (Idle: ToUlong(idle), Kernel: ToUlong(kernel), User: ToUlong(user));
        var previous = _lastTimes;
        _lastTimes = current;
        if (previous is not { } p)
        {
            return null;
        }

        // kernel time includes idle time
        var idleDelta = current.Idle - p.Idle;
        var totalDelta = (current.Kernel - p.Kernel) + (current.User - p.User);
        if (totalDelta == 0 || idleDelta > totalDelta)
        {
            return null;
        }

        return Math.Round(100.0 * (totalDelta - idleDelta) / totalDelta, 1);
    }

    internal static (long? TotalMb, long? AvailableMb) Memory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return (null, null);
        }

        return ((long)(status.ullTotalPhys / 1024 / 1024), (long)(status.ullAvailPhys / 1024 / 1024));
    }

    internal static bool InstallerBusy()
    {
        // Windows Installer holds this mutex for the whole time an install/uninstall runs (one at a time per machine).
        try
        {
            if (Mutex.TryOpenExisting(@"Global\_MSIExecute", out var mutex))
            {
                mutex.Dispose();
                return true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // exists but not openable by us: it still means an install is running
            return true;
        }
        catch (Exception)
        {
        }

        return false;
    }

    internal static List<string> RebootPendingReasons()
    {
        var reasons = new List<string>();
        try
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"))
            {
                if (key is not null)
                {
                    reasons.Add("componentServicing");
                }
            }

            using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
            {
                if (key is not null)
                {
                    reasons.Add("windowsUpdate");
                }
            }

            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
            {
                if (key?.GetValue("PendingFileRenameOperations") is string[] { Length: > 0 })
                {
                    reasons.Add("pendingFileRename");
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
        }

        return reasons;
    }

    internal static List<ServerDriveSnapshot> Drives()
    {
        var list = new List<ServerDriveSnapshot>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                {
                    continue;
                }

                list.Add(new ServerDriveSnapshot
                {
                    Letter = drive.Name[..1].ToUpperInvariant(),
                    TotalMb = drive.TotalSize / 1024 / 1024,
                    FreeMb = drive.AvailableFreeSpace / 1024 / 1024,
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return list;
    }

    internal static List<ServerServiceSnapshot> ServiceStates(IEnumerable<string> names)
    {
        var list = new List<ServerServiceSnapshot>();
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string status;
            try
            {
                using var sc = new ServiceController(name);
                status = sc.Status.ToString();
            }
            catch (InvalidOperationException)
            {
                status = "NotInstalled";
            }
            catch (Exception)
            {
                status = "Unknown";
            }

            list.Add(new ServerServiceSnapshot { Name = name, Status = status });
        }

        return list;
    }

    private static (int? Build, string? Name) OsVersion()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var build = int.TryParse(key?.GetValue("CurrentBuildNumber") as string, out var b) ? b : (int?)null;
            return (build, key?.GetValue("ProductName") as string);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return (null, null);
        }
    }

    private static ulong ToUlong(FILETIME t) => ((ulong)(uint)t.dwHighDateTime << 32) | (uint)t.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public int dwLowDateTime;
        public int dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);
}

/// <summary>Writes server-snapshot.json every <see cref="WatchdogOptions.ServerSnapshotIntervalSeconds"/> (atomic replace).</summary>
public sealed class ServerSnapshotWriter(
    IOptions<WatchdogOptions> options,
    ServerSnapshotCollector collector,
    TimeProvider time,
    ILogger<ServerSnapshotWriter> logger) : BackgroundService
{
    private bool _warned;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.ServerSnapshotIntervalSeconds;
        if (interval <= 0)
        {
            return;
        }

        // first CPU sample is only a baseline
        collector.SampleCpu();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, interval)), time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            WriteOnce();
        }
    }

    internal void WriteOnce()
    {
        var path = options.Value.ServerSnapshotPath;
        try
        {
            var snapshot = collector.Collect(time.GetUtcNow());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, ProvisioningProtocol.JsonOptions));
            File.Move(tmp, path, overwrite: true);
            _warned = false;
        }
        catch (Exception ex)
        {
            if (!_warned)
            {
                _warned = true;
                logger.LogWarning(ex, "Could not write {Path}; the provisioning engine then uses its default slots.", path);
            }
        }
    }
}
