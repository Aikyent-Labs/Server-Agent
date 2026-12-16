using System.Text.Json;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.WatchdogAgent.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.WatchdogAgent.Provisioning;

/// <summary>
/// recovery-history.json: the last 20 Watchdog restarts of the Control Agent, with the reason. The Control Agent
/// reports it to CloudOrc (provision.engine.status), so the admin panel can show "agent restarted by Watchdog because...".
/// Best effort: a failed write is logged and never blocks recovery.
/// </summary>
public sealed class RecoveryHistoryFile(IOptions<WatchdogOptions> options, ILogger<RecoveryHistoryFile> logger)
{
    public const int MaxRecords = 20;

    private readonly Lock _gate = new();

    public string FilePath => options.Value.RecoveryHistoryPath;

    public IReadOnlyList<WatchdogRecoveryRecord> Read()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<WatchdogRecoveryRecord>>(File.ReadAllText(FilePath), ProvisioningProtocol.JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public void Append(WatchdogRecoveryRecord record)
    {
        lock (_gate)
        {
            try
            {
                var records = Read().ToList();
                records.Add(record);
                if (records.Count > MaxRecords)
                {
                    records.RemoveRange(0, records.Count - MaxRecords);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(records, ProvisioningProtocol.JsonOptions));
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not write {Path}.", FilePath);
            }
        }
    }
}
