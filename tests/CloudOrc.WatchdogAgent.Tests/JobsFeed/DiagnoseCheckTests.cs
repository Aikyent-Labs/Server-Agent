using System.Diagnostics;
using System.Text.Json;
using CloudOrc.WatchdogAgent.JobsFeed.Diagnostics;

namespace CloudOrc.WatchdogAgent.Tests.JobsFeed;

/// <summary>Read-only checks against this PC (nothing is created or changed).</summary>
public sealed class DiagnoseCheckTests
{
    private static JsonElement P(object value) => JsonSerializer.SerializeToElement(value);

    private static DiagnoseRequest Request(params (string Kind, object Params)[] checks) => new()
    {
        Id = "r1",
        Checks = checks.Select(c => new DiagnoseCheckRequest { Kind = c.Kind, Params = P(c.Params) }).ToList()
    };

    [Fact]
    public async Task Unknown_kind_answers_unsupported_with_ok_null()
    {
        var runner = new DiagnoseRunner([new DiskCheck()], TimeSpan.FromSeconds(5));
        var result = Assert.Single(await runner.RunAsync(Request(("registryDump", new { })), CancellationToken.None));

        Assert.Equal("registryDump", result.Kind);
        Assert.Null(result.Ok);
        Assert.Equal("unsupported", result.Detail);
    }

    [Fact]
    public async Task A_check_that_does_not_stop_in_time_is_answered_timed_out()
    {
        var runner = new DiagnoseRunner([new BlockingCheck()], TimeSpan.FromMilliseconds(200));
        var watch = Stopwatch.StartNew();
        var result = Assert.Single(await runner.RunAsync(Request(("block", new { })), CancellationToken.None));

        Assert.False(result.Ok);
        Assert.StartsWith("timed out", result.Detail);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_throwing_check_is_answered_not_ok_and_secrets_are_redacted()
    {
        var runner = new DiagnoseRunner([new ThrowingCheck()], TimeSpan.FromSeconds(5));
        var result = Assert.Single(await runner.RunAsync(Request(("throw", new { })), CancellationToken.None));

        Assert.False(result.Ok);
        Assert.Contains("check failed", result.Detail);
        Assert.DoesNotContain("hunter2", result.Detail);
    }

    [Fact]
    public async Task Service_check_reads_a_running_service_and_a_missing_one()
    {
        var running = await new ServiceCheck().RunAsync(P(new { name = "Winmgmt" }), CancellationToken.None);
        Assert.True(running.Ok, running.Detail);
        Assert.Equal("Running", running.Evidence["status"]);

        var missing = await new ServiceCheck().RunAsync(P(new { name = "CloudOrcNoSuchService" }), CancellationToken.None);
        Assert.False(missing.Ok);
        Assert.Equal(false, missing.Evidence["installed"]);

        Assert.False((await new ServiceCheck().RunAsync(P(new { }), CancellationToken.None)).Ok);
    }

    [Fact]
    public async Task Disk_check_lists_fixed_drives()
    {
        var result = await new DiskCheck().RunAsync(P(new { }), CancellationToken.None);
        Assert.NotNull(result.Ok);
        Assert.NotEmpty(Assert.IsAssignableFrom<System.Collections.IEnumerable>(result.Evidence["disks"]).Cast<object>());
    }

    [Fact]
    public async Task Missing_local_user_and_group_are_reported_as_not_existing()
    {
        var user = await new LocalUserCheck().RunAsync(P(new { username = @".\cloudorc_no_such_user_x" }), CancellationToken.None);
        Assert.False(user.Ok);
        Assert.Equal(false, user.Evidence["exists"]);
        Assert.Equal("cloudorc_no_such_user_x", user.Evidence["username"]);

        var group = await new LocalGroupCheck().RunAsync(P(new { name = "CC_cloudorc_no_such_group_x" }), CancellationToken.None);
        Assert.False(group.Ok, group.Detail);
        Assert.Equal(false, group.Evidence["exists"]);
    }

    [Fact]
    public async Task Builtin_group_by_sid_is_found_with_its_members()
    {
        // S-1-5-32-544 = Administrators, whatever the Windows language
        var group = await new LocalGroupCheck().RunAsync(P(new { name = "sid:S-1-5-32-544" }), CancellationToken.None);
        Assert.True(group.Ok, group.Detail);
        Assert.Equal(true, group.Evidence["exists"]);
    }

    [Fact]
    public async Task File_check_reports_size_and_missing_files()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "12345");
            var found = await new FileCheck().RunAsync(P(new { path }), CancellationToken.None);
            Assert.True(found.Ok);
            Assert.Equal(5L, found.Evidence["sizeBytes"]);
        }
        finally
        {
            File.Delete(path);
        }

        var missing = await new FileCheck().RunAsync(P(new { path }), CancellationToken.None);
        Assert.False(missing.Ok);
    }

    [Fact]
    public async Task Process_check_finds_this_test_process()
    {
        using var self = Process.GetCurrentProcess();
        var result = await new ProcessCheck().RunAsync(P(new { name = self.ProcessName + ".exe" }), CancellationToken.None);
        Assert.True(result.Ok, result.Detail);

        var none = await new ProcessCheck().RunAsync(P(new { name = "cloudorc-no-such-process" }), CancellationToken.None);
        Assert.False(none.Ok);
    }

    [Fact]
    public async Task Event_log_check_runs_and_caps_at_twenty()
    {
        var result = await new EventLogCheck().RunAsync(P(new { sinceMinutes = 24 * 60 }), CancellationToken.None);
        var events = Assert.IsAssignableFrom<System.Collections.IEnumerable>(result.Evidence["events"]).Cast<object>().ToList();
        Assert.True(events.Count <= EventLogCheck.MaxEvents);
        Assert.Equal(24 * 60, result.Evidence["sinceMinutes"]);
    }

    private sealed class BlockingCheck : IDiagnoseCheck
    {
        public string Kind => "block";

        public Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken)
        {
            Thread.Sleep(3000); // ignores the token, like a blocking Windows call
            return Task.FromResult(new DiagnoseCheckResult { Kind = Kind, Ok = true });
        }
    }

    private sealed class ThrowingCheck : IDiagnoseCheck
    {
        public string Kind => "throw";

        public Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("connect failed: password=hunter2");
    }
}
