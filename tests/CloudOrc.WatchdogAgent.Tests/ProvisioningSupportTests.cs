using System.Text.Json;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.WatchdogAgent.Configuration;
using CloudOrc.WatchdogAgent.Provisioning;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CloudOrc.WatchdogAgent.Tests;

public sealed class ProvisioningSupportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cloudorc-wd-tests", Guid.NewGuid().ToString("N"));
    private readonly WatchdogOptions _options;

    public ProvisioningSupportTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new WatchdogOptions
        {
            DataDirectory = _dir,
            ProvisioningHeartbeatPath = Path.Combine(_dir, "engine-heartbeat.json"),
            ProvisioningHeartbeatStaleSeconds = 120,
        };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private void WriteHeartbeat(DateTimeOffset at, int pid, bool degraded = false) =>
        File.WriteAllText(_options.ProvisioningHeartbeatPath, JsonSerializer.Serialize(new ProvisioningEngineHeartbeat
        {
            WrittenAt = at,
            Pid = pid,
            Degraded = degraded,
            DegradedReason = degraded ? "step j1/tally did not stop" : null
        }, ProvisioningProtocol.JsonOptions));

    private EngineHeartbeatProbe Probe(DateTimeOffset now) => new(Options.Create(_options), new FixedTime(now));

    [Fact]
    public void No_heartbeat_file_means_engine_not_in_use_and_is_never_a_failure()
    {
        Assert.Null(Probe(DateTimeOffset.UtcNow).Check(1234));
    }

    [Fact]
    public void Fresh_heartbeat_is_fine()
    {
        var now = DateTimeOffset.UtcNow;
        WriteHeartbeat(now.AddSeconds(-10), 1234);
        Assert.Null(Probe(now).Check(1234));
    }

    [Fact]
    public void Stale_heartbeat_of_the_running_agent_is_a_failure()
    {
        var now = DateTimeOffset.UtcNow;
        WriteHeartbeat(now.AddSeconds(-300), 1234);
        Assert.Contains("heartbeat", Probe(now).Check(1234));
    }

    [Fact]
    public void Old_file_from_an_earlier_process_is_ignored()
    {
        // e.g. the engine was switched off: the file stays but must not cause restarts
        var now = DateTimeOffset.UtcNow;
        WriteHeartbeat(now.AddDays(-3), 999);
        Assert.Null(Probe(now).Check(1234));
        Assert.Null(Probe(now).Check(null));
    }

    [Fact]
    public void Degraded_engine_is_a_failure()
    {
        var now = DateTimeOffset.UtcNow;
        WriteHeartbeat(now, 1234, degraded: true);
        Assert.Contains("degraded", Probe(now).Check(1234));
    }

    [Fact]
    public void Unreadable_heartbeat_is_ignored()
    {
        File.WriteAllText(_options.ProvisioningHeartbeatPath, "{ not json");
        Assert.Null(Probe(DateTimeOffset.UtcNow).Check(1234));
    }

    [Fact]
    public void Check_can_be_switched_off()
    {
        var now = DateTimeOffset.UtcNow;
        WriteHeartbeat(now.AddSeconds(-300), 1234);
        _options.ProvisioningHeartbeatStaleSeconds = 0;
        Assert.Null(Probe(now).Check(1234));
    }

    [Fact]
    public void Recovery_history_keeps_the_last_twenty()
    {
        var history = new RecoveryHistoryFile(Options.Create(_options), NullLogger<RecoveryHistoryFile>.Instance);
        for (var i = 0; i < 25; i++)
        {
            history.Append(new WatchdogRecoveryRecord { At = DateTimeOffset.UtcNow, Reason = "r" + i, RestartIssued = true, HealthyAfter = i % 2 == 0 });
        }

        var records = history.Read();
        Assert.Equal(RecoveryHistoryFile.MaxRecords, records.Count);
        Assert.Equal("r5", records[0].Reason);
        Assert.Equal("r24", records[^1].Reason);
    }

    [Fact]
    public void Server_snapshot_reads_this_machine_and_is_written_as_json()
    {
        _options.WatchedServices = ["Winmgmt", "CloudOrcServiceThatDoesNotExist"];
        var collector = new ServerSnapshotCollector(Options.Create(_options));
        collector.SampleCpu();
        Thread.Sleep(250);
        var writer = new ServerSnapshotWriter(Options.Create(_options), collector, TimeProvider.System, NullLogger<ServerSnapshotWriter>.Instance);

        writer.WriteOnce();

        var snapshot = JsonSerializer.Deserialize<ServerSnapshot>(File.ReadAllText(_options.ServerSnapshotPath), ProvisioningProtocol.JsonOptions)!;
        Assert.True(snapshot.TotalMemoryMb > 0);
        Assert.True(snapshot.AvailableMemoryMb > 0);
        Assert.NotNull(snapshot.CpuPercent);
        Assert.InRange(snapshot.CpuPercent!.Value, 0, 100);
        Assert.NotEmpty(snapshot.Drives);
        Assert.NotNull(snapshot.OsBuild);
        Assert.Equal("Running", snapshot.Services.Single(s => s.Name == "Winmgmt").Status);
        Assert.Equal("NotInstalled", snapshot.Services.Single(s => s.Name == "CloudOrcServiceThatDoesNotExist").Status);
    }
}
