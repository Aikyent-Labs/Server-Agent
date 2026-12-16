using System.Text.Json;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Provisioning;
using CloudOrc.ControlAgent.Provisioning.Steps;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using static CloudOrc.ControlAgent.Tests.Provisioning.ProvisioningTestKit;

namespace CloudOrc.ControlAgent.Tests.Provisioning;

/// <summary>Fixes from the pre-release review (the agent is not changed after this release).</summary>
public sealed class ProvisioningReviewFixTests
{
    private const string ExecParams = """{"script":"x","execCompatible":true}""";

    [Fact]
    public void Exec_step_is_one_attempt_even_when_the_spec_asks_for_more()
    {
        using var h = new EngineHarness();
        var calls = 0;
        h.Executor.On("exec", (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(StepOutcome.Fail(ProvisioningReasonCodes.StepError, "crash")); // retryable, not an exec result
        });

        h.Submit(Job("j1", Step("exec", maxAttempts: 3, parameters: ExecParams)));
        h.WaitForState("j1", ProvisioningJobStates.Failed);

        Assert.Equal(1, calls);
        var failed = h.Sink.For("j1").Single(e => e.Type == ProvisioningEventTypes.StepFailed);
        Assert.Equal("crash", failed.Stderr); // still reaches the backend as an exec result
        Assert.Equal("", failed.Output);
    }

    [Fact]
    public void Exec_step_interrupted_by_an_agent_restart_is_not_run_again()
    {
        using var h = new EngineHarness();
        h.Executor.On("exec", (_, _) => new TaskCompletionSource<StepOutcome>().Task); // "agent stopped here"
        h.Submit(Job("j1", Step("exec", parameters: ExecParams)));
        WaitUntil(() => h.Store.GetSteps("j1").Single().State == ProvisioningStepStates.Running, h.Engine);

        var executor2 = new ScriptedExecutor();
        using var engine2 = h.Create(h.Store, executor2);
        WaitUntil(() => h.JobState("j1") == ProvisioningJobStates.Failed, engine2);

        Assert.Empty(executor2.Started);
        var step = h.Store.GetSteps("j1").Single();
        Assert.Equal(ProvisioningReasonCodes.AgentRestarted, step.ReasonCode);
        var failed = h.Sink.For("j1").Last(e => e.Type == ProvisioningEventTypes.StepFailed);
        Assert.Contains("not run again", failed.Stderr);
    }

    [Fact]
    public void Exec_step_stopped_at_its_time_limit_is_an_exec_timeout_without_retry()
    {
        using var h = new EngineHarness();
        h.Engine.TimeoutFor = _ => TimeSpan.FromMilliseconds(100);
        h.Engine.HungGraceOverride = TimeSpan.FromSeconds(5);
        var calls = 0;
        h.Executor.On("exec", async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(Timeout.Infinite, ct);
            return StepOutcome.Ok("never");
        });

        h.Submit(Job("j1", Step("exec", maxAttempts: 3, timeoutSeconds: 10, parameters: ExecParams)));
        h.WaitForState("j1", ProvisioningJobStates.Failed);

        Assert.Equal(1, calls);
        var failed = h.Sink.For("j1").Single(e => e.Type == ProvisioningEventTypes.StepFailed);
        Assert.False(string.IsNullOrEmpty(failed.Stderr));
        Assert.Equal(ProvisioningReasonCodes.StepTimeout, failed.ReasonCode);
    }

    [Fact]
    public void Hung_step_asks_for_a_restart_only_when_nothing_else_runs()
    {
        using var h = new EngineHarness();
        h.Engine.TimeoutFor = seconds => seconds == 10 ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromMinutes(5);
        h.Engine.HungGraceOverride = TimeSpan.FromMilliseconds(100);
        var stuck = new ManualResetEventSlim(false);
        var other = new TaskCompletionSource<StepOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.On("stuck", (_, _) => Task.Run(() =>
        {
            stuck.Wait(TimeSpan.FromSeconds(20));
            return StepOutcome.Ok("late");
        }));
        h.Executor.On("other", (_, _) => other.Task); // another customer's long step

        h.Submit(Job("j-other", "customer", "c2", 0, Step("other", timeoutSeconds: 600)));
        WaitUntil(() => h.Engine.RunningStepCount == 1, h.Engine);
        h.Submit(Job("j1", "customer", "c1", 0, Step("stuck", timeoutSeconds: 10)));
        h.WaitForState("j1", ProvisioningJobStates.Failed);

        Thread.Sleep(1100);
        h.Engine.Tick();
        Assert.False(ReadHeartbeat(h).Degraded); // the other step still runs: no restart yet
        Assert.True(h.Engine.GetEngineSnapshot().Degraded); // but nothing new starts

        other.SetResult(StepOutcome.Ok("done"));
        h.WaitForState("j-other", ProvisioningJobStates.Succeeded);
        Thread.Sleep(1100);
        h.Engine.Tick();
        Assert.True(ReadHeartbeat(h).Degraded); // now the Watchdog may restart the agent
        stuck.Set();
    }

    [Fact]
    public void Released_update_hold_lets_work_start_again()
    {
        using var h = new EngineHarness();
        Assert.True(h.Engine.PrepareForUpdate()); // idle: holds new steps
        h.Submit(Job("j1", Step("a")));
        for (var i = 0; i < 5; i++)
        {
            h.Engine.Tick();
            Thread.Sleep(10);
        }

        Assert.Empty(h.Executor.Started);
        h.Engine.ReleaseUpdateHold(); // e.g. the download failed
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);
    }

    [Fact]
    public void Database_from_an_early_build_without_the_exec_columns_is_upgraded()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "provisioning.db");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE prov_jobs(job_id TEXT PRIMARY KEY, kind TEXT NOT NULL, slot_class TEXT NOT NULL, priority INTEGER NOT NULL DEFAULT 0,
                  customer_key TEXT, label TEXT, state TEXT NOT NULL, spec TEXT, spec_hash TEXT, context_json TEXT, created_at TEXT NOT NULL,
                  started_at TEXT, ended_at TEXT, cancel_requested INTEGER NOT NULL DEFAULT 0, reason_code TEXT, message TEXT,
                  last_sequence INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE prov_steps(job_id TEXT NOT NULL, step_key TEXT NOT NULL, ordinal INTEGER NOT NULL, kind TEXT NOT NULL, label TEXT,
                  progress_key TEXT, state TEXT NOT NULL, attempts INTEGER NOT NULL DEFAULT 0, max_attempts INTEGER NOT NULL DEFAULT 3,
                  not_before TEXT, started_at TEXT, ended_at TEXT, reason_code TEXT, message TEXT, output TEXT, result_value TEXT,
                  PRIMARY KEY(job_id, step_key));
                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();
        }

        var store = new ProvisioningStore(path, new PlainSpecProtector(), NullLogger<ProvisioningStore>.Instance);
        using var h = new EngineHarness(sharedStore: store);
        h.Executor.On("exec", (_, _) => Task.FromResult(new StepOutcome
        {
            Succeeded = true, Retryable = false, Message = "ok", Output = "line", Stderr = null, ExitCode = 3, ExecResult = true
        }));
        h.Submit(Job("j1", Step("exec", parameters: ExecParams)));
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);
        Assert.Equal(3, h.Store.GetSteps("j1").Single().ExitCode);
    }

    [Fact]
    public void A_job_that_cannot_be_read_back_does_not_stop_the_others_or_the_engine()
    {
        using var h = new EngineHarness();
        h.Executor.On("a", (_, _) => new TaskCompletionSource<StepOutcome>().Task); // both stop with the "old process"
        h.Executor.On("b", (_, _) => new TaskCompletionSource<StepOutcome>().Task);
        h.Submit(Job("bad", "customer", "c1", 0, Step("a")));
        h.Submit(Job("good", "customer", "c2", 0, Step("b")));
        WaitUntil(() => h.Store.GetSteps("bad").Single().State == ProvisioningStepStates.Running
                        && h.Store.GetSteps("good").Single().State == ProvisioningStepStates.Running, h.Engine);

        using (var connection = new SqliteConnection($"Data Source={h.Store.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE prov_jobs SET context_json = '{not json' WHERE job_id = 'bad';";
            cmd.ExecuteNonQuery();
        }

        var executor2 = new ScriptedExecutor();
        using var engine2 = h.Create(h.Store, executor2);
        WaitUntil(() => h.JobState("good") == ProvisioningJobStates.Succeeded, engine2);
        Assert.Equal(ProvisioningJobStates.Failed, h.JobState("bad"));
    }

    [Fact]
    public void Exec_outcome_wrapping_keeps_real_exec_results()
    {
        var real = new StepOutcome { Succeeded = false, Retryable = false, Output = "o", Stderr = "e", ExitCode = 2, ExecResult = true };
        Assert.Same(real, ProvisioningEngine.AsExecOutcome(real));

        var engineFailure = ProvisioningEngine.AsExecOutcome(StepOutcome.Fail(ProvisioningReasonCodes.StepHung, "did not stop", retryable: false));
        Assert.True(engineFailure.ExecResult);
        Assert.False(engineFailure.Retryable);
        Assert.Equal("did not stop", engineFailure.Stderr);
        Assert.Equal("", engineFailure.Output);
    }

    private static ProvisioningEngineHeartbeat ReadHeartbeat(EngineHarness h) =>
        JsonSerializer.Deserialize<ProvisioningEngineHeartbeat>(File.ReadAllText(h.Engine.HeartbeatFilePath), ProvisioningProtocol.JsonOptions)!;
}

/// <summary>Real runspaces, harmless scripts only.</summary>
public sealed class ExecRunspaceIsolationTests : IDisposable
{
    private readonly RunspacePoolScriptRunner _runner = new(1, NullLogger<RunspacePoolScriptRunner>.Instance);

    public void Dispose() => _runner.Dispose();

    [Fact]
    public async Task Exec_script_never_sees_functions_or_strict_mode_left_by_another_script()
    {
        // A pooled script that succeeds leaves a function, an alias and StrictMode in its runspace.
        var polluter = await _runner.RunAsync(
            "Set-StrictMode -Version Latest; function global:Get-Date { 'fake' }; Set-Alias -Name ls -Value Get-Date -Scope Global; 'done'",
            CancellationToken.None);
        Assert.Empty(polluter.Errors);

        var step = new PowerShellStep(_runner);
        var outcome = await step.ExecuteAsync(new StepContext
        {
            JobId = "j",
            Step = Step("exec", parameters: JsonSerializer.Serialize(new { script = "$y = $notDefined; (Get-Date).GetType().Name", execCompatible = true })),
            Attempt = 1,
            WorkDirectory = Path.GetTempPath(),
            StepResults = new Dictionary<string, string>(),
            Logger = NullLogger.Instance
        }, CancellationToken.None);

        Assert.True(outcome.Succeeded, outcome.Stderr);
        Assert.Equal("DateTime", outcome.Output);
    }

    [Fact]
    public async Task Cancelling_a_script_that_ignores_stop_returns_at_once()
    {
        using var cts = new CancellationTokenSource();
        var run = _runner.RunAsync("[System.Threading.Thread]::Sleep(4000); 'late'", cts.Token, fresh: true);
        await Task.Delay(500);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        cts.Cancel(); // must not wait for the script
        watch.Stop();
        Assert.True(watch.ElapsedMilliseconds < 1000, $"Cancel blocked for {watch.ElapsedMilliseconds} ms");

        var result = await run;
        Assert.True(result.TimedOutOrCancelled);
    }
}
