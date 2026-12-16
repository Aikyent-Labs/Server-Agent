using System.Text.Json;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.WatchdogAgent.Configuration;
using Microsoft.Extensions.Options;

namespace CloudOrc.WatchdogAgent.Provisioning;

/// <summary>
/// Checks the Control Agent's Provisioning Engine heartbeat file. The service can be "Running" and answer on its
/// health pipe while its provisioning loop is stuck or a step hung inside a native call; that shows up here.
///
/// Deliberately forgiving, so it can never cause a restart loop:
/// - no file (engine off / old agent) = not checked;
/// - file of another process id (left by an earlier run, engine since disabled) = not checked;
/// - unreadable file = not checked this cycle.
/// Only a stale or "degraded" heartbeat of the CURRENT agent process is reported as a failure, which then goes
/// through the same threshold + rate-limited recovery as any other failed health check.
/// </summary>
public sealed class EngineHeartbeatProbe(IOptions<WatchdogOptions> options, TimeProvider time)
{
    /// <returns>null = fine or not applicable; otherwise why the engine is unhealthy.</returns>
    public string? Check(int? controlAgentProcessId)
    {
        var o = options.Value;
        if (o.ProvisioningHeartbeatStaleSeconds <= 0 || controlAgentProcessId is null
            || string.IsNullOrWhiteSpace(o.ProvisioningHeartbeatPath) || !File.Exists(o.ProvisioningHeartbeatPath))
        {
            return null;
        }

        ProvisioningEngineHeartbeat? heartbeat;
        try
        {
            heartbeat = JsonSerializer.Deserialize<ProvisioningEngineHeartbeat>(
                File.ReadAllText(o.ProvisioningHeartbeatPath), ProvisioningProtocol.JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }

        if (heartbeat is null || heartbeat.Pid != controlAgentProcessId.Value)
        {
            return null;
        }

        if (heartbeat.Degraded)
        {
            return $"provisioning engine degraded: {heartbeat.DegradedReason ?? "a step did not stop"}";
        }

        var age = time.GetUtcNow() - heartbeat.WrittenAt;
        if (age > TimeSpan.FromSeconds(o.ProvisioningHeartbeatStaleSeconds))
        {
            return $"provisioning engine heartbeat is {(int)age.TotalSeconds}s old (limit {o.ProvisioningHeartbeatStaleSeconds}s)";
        }

        return null;
    }
}
