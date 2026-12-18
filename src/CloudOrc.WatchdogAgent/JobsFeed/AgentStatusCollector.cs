using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.Agent.Contracts.Versioning;
using CloudOrc.WatchdogAgent.Configuration;
using CloudOrc.WatchdogAgent.ControlAgentManagement;
using CloudOrc.WatchdogAgent.Provisioning;
using Microsoft.Extensions.Options;

namespace CloudOrc.WatchdogAgent.JobsFeed;

public interface IAgentStatusSource
{
    /// <summary>Agents + host numbers for one heartbeat (running jobs are added by the caller).</summary>
    HeartbeatPayload Collect(DateTimeOffset now);

    /// <summary>Is the Control Agent process running right now (latest sample)?</summary>
    bool ControlAgentRunning();
}

/// <summary>
/// The heartbeat's agent + host numbers. The Control Agent's CPU / memory are the very numbers the monitoring cycle
/// already measured for agent-metrics.json (<see cref="AgentMetricsFile.Latest"/>; samplers are delta-based, so a
/// second reader would skew them). The Backup Agent and host CPU use their own samplers. Plain Windows APIs only.
/// </summary>
public sealed class AgentStatusCollector(
    IOptions<WatchdogOptions> watchdogOptions,
    IOptions<JobsFeedOptions> feedOptions,
    AgentMetricsFile metrics) : IAgentStatusSource
{
    private static readonly TimeSpan SampleMaxAge = TimeSpan.FromSeconds(60);

    private readonly ProcessResourceSampler _controlAgentFallback = ProcessResourceSampler.ForProcessName(watchdogOptions.Value.ControlAgentProcessName);
    private readonly ProcessResourceSampler _backupAgent = new(() =>
        ServiceProcessLocator.TryGetProcessId(feedOptions.Value.BackupAgentServiceName) is { } pid ? TryGetProcess(pid) : null);
    private readonly ServerSnapshotCollector _hostCpu = new(watchdogOptions);
    private readonly Dictionary<int, string?> _versions = [];
    private readonly Lock _sync = new();

    public bool ControlAgentRunning() => ControlAgentSample().IsRunning;

    public HeartbeatPayload Collect(DateTimeOffset now)
    {
        lock (_sync)
        {
            var control = ControlAgentSample();
            var backup = _backupAgent.Sample();
            var (totalMb, availableMb) = ServerSnapshotCollector.Memory();
            return new HeartbeatPayload
            {
                At = now,
                WatchdogVersion = AgentVersionInfo.GetVersion(),
                Agents =
                [
                    HeartbeatAgent.From(HeartbeatAgent.ServerAgent, control, VersionOf(control.ProcessId), EngineHeartbeatAt(control.ProcessId)),
                    HeartbeatAgent.From(HeartbeatAgent.BackupAgent, backup, VersionOf(backup.ProcessId), null)
                ],
                Host = new HeartbeatHost
                {
                    CpuPercent = _hostCpu.SampleCpu(),
                    MemoryUsedPercent = HeartbeatHost.UsedPercent(totalMb, availableMb),
                    Disks = ServerSnapshotCollector.Drives().Select(d => new HeartbeatDisk
                    {
                        Drive = d.Letter + ":",
                        FreeGb = Math.Round(d.FreeMb / 1024.0, 1),
                        TotalGb = Math.Round(d.TotalMb / 1024.0, 1)
                    }).ToList()
                }
            };
        }
    }

    private ProcessResourceSnapshot ControlAgentSample()
    {
        var latest = metrics.Latest;
        return latest is not null && DateTimeOffset.UtcNow - latest.MeasuredAt <= SampleMaxAge ? latest.Agent : _controlAgentFallback.Sample();
    }

    /// <summary>The engine's heartbeat time when it belongs to the running process (proof the engine loop moves).</summary>
    private DateTimeOffset? EngineHeartbeatAt(int? pid)
    {
        var path = watchdogOptions.Value.ProvisioningHeartbeatPath;
        if (pid is null || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var heartbeat = JsonSerializer.Deserialize<ProvisioningEngineHeartbeat>(File.ReadAllText(path), ProvisioningProtocol.JsonOptions);
            return heartbeat is not null && heartbeat.Pid == pid ? heartbeat.WrittenAt : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private string? VersionOf(int? pid)
    {
        if (pid is not { } id)
        {
            return null;
        }

        if (_versions.TryGetValue(id, out var cached))
        {
            return cached;
        }

        string? version = null;
        try
        {
            using var process = Process.GetProcessById(id);
            var file = process.MainModule?.FileName;
            if (file is not null)
            {
                var info = FileVersionInfo.GetVersionInfo(file);
                version = string.IsNullOrWhiteSpace(info.ProductVersion) ? info.FileVersion : info.ProductVersion;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or FileNotFoundException)
        {
        }

        if (_versions.Count > 20)
        {
            _versions.Clear();
        }

        _versions[id] = version;
        return version;
    }

    private static Process? TryGetProcess(int pid)
    {
        try
        {
            return Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>PID of a Windows service's process (QueryServiceStatusEx; no WMI - it is blocked in agent context).</summary>
public static class ServiceProcessLocator
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const int ScStatusProcessInfo = 0;
    private const uint ServiceRunning = 0x4;

    public static int? TryGetProcessId(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return null;
        }

        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var service = OpenServiceW(scm, serviceName, ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                return null; // not installed
            }

            try
            {
                var size = Marshal.SizeOf<ServiceStatusProcess>();
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!QueryServiceStatusEx(service, ScStatusProcessInfo, buffer, (uint)size, out _))
                    {
                        return null;
                    }

                    var status = Marshal.PtrToStructure<ServiceStatusProcess>(buffer);
                    return status.CurrentState == ServiceRunning && status.ProcessId != 0 ? (int)status.ProcessId : null;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, IntPtr buffer, uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
