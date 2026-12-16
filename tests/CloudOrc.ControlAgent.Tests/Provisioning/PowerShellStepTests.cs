using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Provisioning;
using CloudOrc.ControlAgent.Provisioning.Steps;
using Microsoft.Extensions.Logging.Abstractions;
using static CloudOrc.ControlAgent.Tests.Provisioning.ProvisioningTestKit;

namespace CloudOrc.ControlAgent.Tests.Provisioning;

/// <summary>Real runspace pool, harmless scripts only (Write-Output / variables).</summary>
public sealed class PowerShellStepTests : IDisposable
{
    private readonly RunspacePoolScriptRunner _runner = new(2, NullLogger<RunspacePoolScriptRunner>.Instance);

    public void Dispose() => _runner.Dispose();

    private Task<StepOutcome> Run(string script, string? marker = null, Dictionary<string, string>? results = null)
    {
        var parameters = System.Text.Json.JsonSerializer.Serialize(new { script, successMarker = marker });
        return new PowerShellStep(_runner).ExecuteAsync(new StepContext
        {
            JobId = "job-1",
            Step = Step("ps", ProvisioningStepKinds.PowerShell, parameters: parameters),
            Attempt = 1,
            WorkDirectory = Path.GetTempPath(),
            StepResults = results ?? new Dictionary<string, string>(),
            Logger = NullLogger.Instance
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Clean_script_succeeds_and_output_is_kept()
    {
        var result = await Run("Write-Output 'folders ready'");
        Assert.True(result.Succeeded, result.Message);
        Assert.Contains("folders ready", result.Output);
    }

    [Fact]
    public async Task Throw_and_exit_code_fail_the_step()
    {
        Assert.False((await Run("throw 'user create failed'")).Succeeded);
        Assert.False((await Run("Write-Output 'x'; exit 3")).Succeeded);
    }

    [Fact]
    public async Task Success_marker_wins_over_harmless_errors()
    {
        var result = await Run("Write-Error 'already exists'; Write-Output 'PROVISION_OK'", marker: "PROVISION_OK");
        Assert.True(result.Succeeded, result.Message);
    }

    [Fact]
    public async Task Reused_runspaces_do_not_leak_variables_between_jobs()
    {
        for (var i = 0; i < 4; i++)
        {
            Assert.True((await Run("$secretFromEarlierJob = 'pw'; Write-Output 'set'")).Succeeded);
            var check = await Run("if ($null -ne $secretFromEarlierJob) { Write-Output 'LEAKED' } else { Write-Output 'clean' }");
            Assert.Contains("clean", check.Output);
            Assert.DoesNotContain("LEAKED", check.Output);
        }
    }

    private Task<StepOutcome> RunExec(string script) =>
        new PowerShellStep(_runner).ExecuteAsync(new StepContext
        {
            JobId = "job-1",
            Step = Step("ps", ProvisioningStepKinds.PowerShell,
                parameters: System.Text.Json.JsonSerializer.Serialize(new { script, execCompatible = true })),
            Attempt = 1,
            WorkDirectory = Path.GetTempPath(),
            StepResults = new Dictionary<string, string>(),
            Logger = NullLogger.Instance
        }, CancellationToken.None);

    [Fact]
    public async Task Exec_mode_returns_every_line_like_powershell_exec()
    {
        var result = await RunExec("1..60 | ForEach-Object { Write-Output \"line $_\" }; Write-Output '{\"ok\":true}'");

        Assert.True(result.Succeeded);
        Assert.True(result.ExecResult);
        Assert.False(result.Retryable);
        var lines = result.Output!.Split('\n');
        Assert.Equal(61, lines.Length); // all lines, not the last 40
        Assert.Equal("line 1", lines[0]);
        Assert.Equal("{\"ok\":true}", lines[^1]);
        Assert.Null(result.Stderr);
    }

    [Fact]
    public async Task Exec_mode_judges_like_powershell_exec()
    {
        // exit code is reported, not judged (same as powershell-exec)
        var exit = await RunExec("Write-Output 'done'; exit 5");
        Assert.True(exit.Succeeded);
        Assert.Equal(5, exit.ExitCode);

        // any error record fails it, and the text comes back as stderr
        var error = await RunExec("Write-Output 'partial'; Write-Error 'user exists'");
        Assert.False(error.Succeeded);
        Assert.False(error.Retryable);
        Assert.Contains("user exists", error.Stderr);
        Assert.Equal("partial", error.Output);
    }

    [Fact]
    public async Task Step_result_placeholders_reach_the_script()
    {
        var result = await Run("Write-Output ('path=' + '{{step:cache}}')", results: new Dictionary<string, string> { ["cache"] = @"C:\cache\it's.exe" });
        Assert.True(result.Succeeded, result.Message);
        Assert.Contains(@"path=C:\cache\it's.exe", result.Output);
    }
}
