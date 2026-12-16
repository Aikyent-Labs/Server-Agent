using System.Text.Json;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Provisioning;
using CloudOrc.ControlAgent.Provisioning.Steps;
using static CloudOrc.ControlAgent.Tests.Provisioning.ProvisioningTestKit;

namespace CloudOrc.ControlAgent.Tests.Provisioning;

public sealed class ProvisioningEngineTests
{
    [Fact]
    public void Steps_run_in_dependency_order_and_job_succeeds_with_spec_wiped()
    {
        using var h = new EngineHarness();
        var reply = h.Submit(Job("j1",
            Step("c", dependsOn: ["b"]),
            Step("a"),
            Step("b", dependsOn: ["a"])));

        Assert.True(reply.Accepted);
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);

        Assert.Equal(["a", "b", "c"], h.Executor.Started.ToArray());
        Assert.Null(h.Store.ReadSpec("j1")); // passwords/scripts are not kept after success
        Assert.All(h.Store.GetSteps("j1"), s => Assert.Equal(ProvisioningStepStates.Succeeded, s.State));
    }

    [Fact]
    public void Independent_steps_use_at_most_the_normal_slots()
    {
        using var h = new EngineHarness(o => o.NormalSlots = 2);
        var gate = new TaskCompletionSource<StepOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var key in new[] { "a", "b", "c", "d" })
        {
            h.Executor.On(key, (_, _) => gate.Task);
        }

        h.Submit(Job("j1", Step("a"), Step("b"), Step("c"), Step("d")));
        WaitUntil(() => h.Engine.RunningStepCount == 2, h.Engine);
        for (var i = 0; i < 5; i++)
        {
            h.Engine.Tick();
            Thread.Sleep(10);
        }

        Assert.Equal(2, h.Engine.RunningStepCount); // the other two wait for a slot
        gate.SetResult(StepOutcome.Ok("ok"));
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);
        Assert.True(h.Executor.MaxConcurrent <= 2);
    }

    [Fact]
    public void Busy_server_shrinks_normal_slots_to_one()
    {
        using var h = new EngineHarness(o => o.NormalSlots = 3);
        h.Pressure.Snapshot = new ServerSnapshot { MeasuredAt = DateTimeOffset.UtcNow, CpuPercent = 97 };
        foreach (var key in new[] { "a", "b", "c" })
        {
            h.Executor.On(key, async (_, ct) =>
            {
                await Task.Delay(80, ct);
                return StepOutcome.Ok("ok");
            });
        }

        h.Submit(Job("j1", Step("a"), Step("b"), Step("c")));
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);

        Assert.Equal(1, h.Executor.MaxConcurrent);
        Assert.Equal(1, h.Engine.GetEngineSnapshot().Slots.Single(s => s.Class == ProvisioningSlotClasses.Normal).EffectiveCapacity);
    }

    [Fact]
    public void Fast_slot_is_separate_so_a_user_job_is_not_stuck_behind_customer_setup()
    {
        using var h = new EngineHarness(o => o.NormalSlots = 1);
        var release = new TaskCompletionSource<StepOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.On("long", (_, _) => release.Task);

        h.Submit(Job("customer", Step("long")));
        h.WaitForState("customer", ProvisioningJobStates.Running);
        h.Submit(Job("user", ProvisioningJobKinds.User, "c2", 0, Step("create-user")));

        h.WaitForState("user", ProvisioningJobStates.Succeeded);
        Assert.Equal(ProvisioningJobStates.Running, h.JobState("customer"));

        release.SetResult(StepOutcome.Ok("ok"));
        h.WaitForState("customer", ProvisioningJobStates.Succeeded);
    }

    [Fact]
    public void Retryable_failure_is_retried_then_succeeds()
    {
        using var h = new EngineHarness();
        var calls = 0;
        h.Executor.On("flaky", (_, _) => Task.FromResult(Interlocked.Increment(ref calls) < 3
            ? StepOutcome.Fail(ProvisioningReasonCodes.StepError, "transient")
            : StepOutcome.Ok("ok")));

        h.Submit(Job("j1", Step("flaky", maxAttempts: 3)));
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);

        Assert.Equal(3, h.Store.GetSteps("j1").Single().Attempts);
        Assert.Equal(2, h.Sink.For("j1").Count(e => e.Type == ProvisioningEventTypes.StepRetrying));
    }

    [Fact]
    public void Retry_waits_for_its_backoff()
    {
        using var h = new EngineHarness(o => o.RetryBackoffSeconds = [3600]);
        h.Executor.On("flaky", (_, _) => Task.FromResult(StepOutcome.Fail(ProvisioningReasonCodes.StepError, "transient")));

        h.Submit(Job("j1", Step("flaky", maxAttempts: 2)));
        WaitUntil(() => h.Sink.For("j1").Any(e => e.Type == ProvisioningEventTypes.StepRetrying), h.Engine);
        for (var i = 0; i < 10; i++)
        {
            h.Engine.Tick();
            Thread.Sleep(10);
        }

        var step = h.Store.GetSteps("j1").Single();
        Assert.Equal(1, step.Attempts);
        Assert.Equal(ProvisioningStepStates.Pending, step.State);
        Assert.NotNull(step.NotBefore);
    }

    [Fact]
    public void Non_retryable_failure_fails_job_and_skips_dependants()
    {
        using var h = new EngineHarness();
        h.Executor.On("users", (_, _) => Task.FromResult(StepOutcome.Fail("PASSWORD_POLICY", "password too short", retryable: false)));

        h.Submit(Job("j1", Step("users", maxAttempts: 3), Step("groups", dependsOn: ["users"]), Step("tally", dependsOn: ["groups"])));
        h.WaitForState("j1", ProvisioningJobStates.Failed);

        var steps = h.Store.GetSteps("j1").ToDictionary(s => s.StepKey);
        Assert.Equal(1, steps["users"].Attempts);
        Assert.Equal(ProvisioningStepStates.Failed, steps["users"].State);
        Assert.Equal(ProvisioningStepStates.Skipped, steps["groups"].State);
        Assert.Equal(ProvisioningStepStates.Skipped, steps["tally"].State);
        Assert.Equal("PASSWORD_POLICY", h.Store.GetJob("j1")!.ReasonCode);
        Assert.NotNull(h.Store.ReadSpec("j1")); // kept for a retry
    }

    [Fact]
    public void Optional_step_failure_does_not_fail_the_job()
    {
        using var h = new EngineHarness();
        h.Executor.On("shortcut", (_, _) => Task.FromResult(StepOutcome.Fail(ProvisioningReasonCodes.StepError, "no desktop", retryable: false)));

        h.Submit(Job("j1", Step("users"), Step("shortcut", optional: true)));
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);
    }

    [Fact]
    public void Retry_command_reruns_only_failed_steps()
    {
        using var h = new EngineHarness();
        var fail = true;
        h.Executor.On("b", (_, _) => Task.FromResult(Volatile.Read(ref fail)
            ? StepOutcome.Fail(ProvisioningReasonCodes.StepError, "broken", retryable: false)
            : StepOutcome.Ok("ok")));

        h.Submit(Job("j1", Step("a"), Step("b", dependsOn: ["a"]), Step("c", dependsOn: ["b"])));
        h.WaitForState("j1", ProvisioningJobStates.Failed);

        Volatile.Write(ref fail, false);
        var reply = h.Engine.Retry("j1");
        Assert.True(reply.Accepted);
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);

        Assert.Equal(1, h.Executor.Started.Count(k => k == "a")); // finished work is kept
        Assert.Equal(2, h.Executor.Started.Count(k => k == "b"));
    }

    [Fact]
    public void Cancel_lets_the_running_step_finish_and_skips_the_rest()
    {
        using var h = new EngineHarness();
        var release = new TaskCompletionSource<StepOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.On("a", (_, _) => release.Task);

        h.Submit(Job("j1", Step("a"), Step("b", dependsOn: ["a"])));
        WaitUntil(() => h.Engine.RunningStepCount == 1, h.Engine);

        Assert.True(h.Engine.Cancel("j1").Accepted);
        Assert.Equal(ProvisioningJobStates.Running, h.JobState("j1"));

        release.SetResult(StepOutcome.Ok("ok"));
        h.WaitForState("j1", ProvisioningJobStates.Cancelled);
        Assert.DoesNotContain("b", h.Executor.Started);
        Assert.Equal(ProvisioningStepStates.Skipped, h.Store.GetSteps("j1").Single(s => s.StepKey == "b").State);
    }

    [Fact]
    public void Drain_holds_queued_jobs_until_resume()
    {
        using var h = new EngineHarness();
        h.Engine.Drain("maintenance");
        h.Submit(Job("j1", Step("a")));
        for (var i = 0; i < 5; i++)
        {
            h.Engine.Tick();
            Thread.Sleep(10);
        }

        Assert.Equal(ProvisioningJobStates.Queued, h.JobState("j1"));
        Assert.True(h.Engine.GetEngineSnapshot().Draining);

        h.Engine.Resume();
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);
    }

    [Fact]
    public void Steps_sharing_a_lock_never_run_together()
    {
        using var h = new EngineHarness(o => o.NormalSlots = 3);
        foreach (var key in new[] { "x", "y", "z" })
        {
            h.Executor.On(key, async (_, ct) =>
            {
                await Task.Delay(80, ct);
                return StepOutcome.Ok("ok");
            });
        }

        h.Submit(Job("j1", Step("x", locks: [ProvisioningLocks.AppControl])));
        h.Submit(Job("j2", Step("y", locks: [ProvisioningLocks.AppControl])));
        h.Submit(Job("j3", Step("z", locks: [ProvisioningLocks.AppControl])));
        h.WaitForState("j3", ProvisioningJobStates.Succeeded);
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);
        h.WaitForState("j2", ProvisioningJobStates.Succeeded);

        Assert.Equal(1, h.Executor.MaxConcurrent);
        Assert.Empty(h.Locks.Snapshot());
    }

    [Fact]
    public void Installer_step_waits_while_another_msiexec_runs()
    {
        using var h = new EngineHarness(o => o.InstallerBusyMaxWaitSeconds = 3600);
        h.Pressure.Installer = true;
        h.Submit(Job("j1", Step("tally", slot: ProvisioningSlotClasses.Heavy, locks: [ProvisioningLocks.Installer])));
        for (var i = 0; i < 5; i++)
        {
            h.Engine.Tick();
            Thread.Sleep(10);
        }

        Assert.Empty(h.Executor.Started);
        h.Pressure.Installer = false;
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);
    }

    [Fact]
    public void Customers_take_turns_so_one_customer_cannot_starve_another()
    {
        using var h = new EngineHarness(o => o.NormalSlots = 1);
        var gate = new TaskCompletionSource<StepOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.On("hold", (_, _) => gate.Task);

        // keep the slot busy while all jobs are queued, so the order is decided by the scheduler only
        h.Submit(Job("blocker", ProvisioningJobKinds.Customer, "zz", 0, Step("hold")));
        WaitUntil(() => h.Engine.RunningStepCount == 1, h.Engine);
        h.Submit(Job("a1", ProvisioningJobKinds.Customer, "A", 0, Step("a1")));
        Thread.Sleep(5);
        h.Submit(Job("a2", ProvisioningJobKinds.Customer, "A", 0, Step("a2")));
        Thread.Sleep(5);
        h.Submit(Job("a3", ProvisioningJobKinds.Customer, "A", 0, Step("a3")));
        Thread.Sleep(5);
        h.Submit(Job("b1", ProvisioningJobKinds.Customer, "B", 0, Step("b1")));
        gate.SetResult(StepOutcome.Ok("ok"));

        foreach (var id in new[] { "a1", "a2", "a3", "b1" })
        {
            h.WaitForState(id, ProvisioningJobStates.Succeeded);
        }

        var order = h.Executor.Started.Where(k => k != "hold").ToList();
        Assert.True(order.IndexOf("b1") <= 1, $"B waited behind A's queue: {string.Join(",", order)}");
    }

    [Fact]
    public void Higher_priority_job_starts_first()
    {
        using var h = new EngineHarness(o => o.NormalSlots = 1);
        var gate = new TaskCompletionSource<StepOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.On("hold", (_, _) => gate.Task);
        h.Submit(Job("blocker", ProvisioningJobKinds.Customer, "zz", 0, Step("hold")));
        WaitUntil(() => h.Engine.RunningStepCount == 1, h.Engine);

        h.Submit(Job("low", ProvisioningJobKinds.Customer, "A", 0, Step("low")));
        h.Submit(Job("high", ProvisioningJobKinds.Customer, "B", 50, Step("high")));
        gate.SetResult(StepOutcome.Ok("ok"));
        h.WaitForState("low", ProvisioningJobStates.Succeeded);

        var order = h.Executor.Started.Where(k => k != "hold").ToList();
        Assert.Equal(["high", "low"], order);
    }

    [Fact]
    public void Same_job_sent_twice_runs_once_and_a_different_job_with_the_same_id_is_refused()
    {
        using var h = new EngineHarness();
        var gate = new TaskCompletionSource<StepOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.On("a", (_, _) => gate.Task);

        var spec = Job("j1", Step("a"));
        Assert.True(h.Submit(spec).Accepted);
        WaitUntil(() => h.Engine.RunningStepCount == 1, h.Engine);

        var again = h.Submit(spec);
        Assert.True(again.Accepted);
        var other = h.Submit(Job("j1", Step("a"), Step("b")));
        Assert.False(other.Accepted);
        Assert.Equal(ProvisioningReasonCodes.JobConflict, other.ReasonCode);

        gate.SetResult(StepOutcome.Ok("ok"));
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);
        var after = h.Submit(spec);
        Assert.True(after.Accepted);
        Assert.Equal(ProvisioningJobStates.Succeeded, after.State);
        Assert.Single(h.Executor.Started);
    }

    [Fact]
    public void Agent_restart_resumes_the_job_and_reruns_the_interrupted_step()
    {
        using var h = new EngineHarness();
        h.Executor.On("b", (_, _) => new TaskCompletionSource<StepOutcome>().Task); // never finishes: "agent stopped here"

        h.Submit(Job("j1", Step("a"), Step("b", dependsOn: ["a"]), Step("c", dependsOn: ["b"])));
        WaitUntil(() => h.Store.GetSteps("j1").Any(s => s.StepKey == "b" && s.State == ProvisioningStepStates.Running), h.Engine);

        // a new process: new engine on the same provisioning.db
        var executor2 = new ScriptedExecutor();
        using var engine2 = h.Create(h.Store, executor2);
        WaitUntil(() => h.JobState("j1") == ProvisioningJobStates.Succeeded, engine2);

        Assert.Equal(["b", "c"], executor2.Started.ToArray()); // "a" is not done again
        Assert.Contains(h.Sink.For("j1"), e => e.Type == ProvisioningEventTypes.JobResumed);
        Assert.Equal(2, h.Store.GetSteps("j1").Single(s => s.StepKey == "b").Attempts);
    }

    [Fact]
    public void Step_that_ignores_its_time_limit_marks_the_engine_degraded()
    {
        using var h = new EngineHarness();
        h.Engine.TimeoutFor = _ => TimeSpan.FromMilliseconds(100);
        h.Engine.HungGraceOverride = TimeSpan.FromMilliseconds(100);
        var stuck = new ManualResetEventSlim(false);
        h.Executor.On("stuck", (_, _) => Task.Run(() =>
        {
            stuck.Wait(TimeSpan.FromSeconds(20)); // ignores cancellation, like a hung native call
            return StepOutcome.Ok("late");
        }));

        h.Submit(Job("j1", Step("stuck", timeoutSeconds: 10)));
        h.WaitForState("j1", ProvisioningJobStates.Failed);

        Assert.Equal(ProvisioningReasonCodes.StepHung, h.Store.GetSteps("j1").Single().ReasonCode);
        Assert.True(h.Engine.GetEngineSnapshot().Degraded);

        // the heartbeat file tells the Watchdog to restart the agent
        Thread.Sleep(1100);
        h.Engine.Tick();
        var heartbeat = JsonSerializer.Deserialize<ProvisioningEngineHeartbeat>(File.ReadAllText(h.Engine.HeartbeatFilePath), ProvisioningProtocol.JsonOptions)!;
        Assert.True(heartbeat.Degraded);
        Assert.Equal(Environment.ProcessId, heartbeat.Pid);

        // nothing new starts while degraded
        h.Submit(Job("j2", Step("x")));
        for (var i = 0; i < 5; i++)
        {
            h.Engine.Tick();
            Thread.Sleep(10);
        }

        Assert.Equal(ProvisioningJobStates.Queued, h.JobState("j2"));
        stuck.Set();
    }

    [Fact]
    public void Step_that_stops_on_timeout_is_a_normal_timeout_failure()
    {
        using var h = new EngineHarness();
        h.Engine.TimeoutFor = _ => TimeSpan.FromMilliseconds(100);
        h.Engine.HungGraceOverride = TimeSpan.FromSeconds(5);
        h.Executor.On("slow", async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return StepOutcome.Ok("never");
        });

        h.Submit(Job("j1", Step("slow", maxAttempts: 1, timeoutSeconds: 10)));
        h.WaitForState("j1", ProvisioningJobStates.Failed);

        Assert.Equal(ProvisioningReasonCodes.StepTimeout, h.Store.GetSteps("j1").Single().ReasonCode);
        Assert.False(h.Engine.GetEngineSnapshot().Degraded);
    }

    [Fact]
    public void Result_of_one_step_is_given_to_later_steps()
    {
        using var h = new EngineHarness();
        h.Executor.On("cache", (_, _) => Task.FromResult(StepOutcome.Ok("cached", resultValue: @"C:\cache\tally.exe")));

        h.Submit(Job("j1", Step("cache"), Step("install", dependsOn: ["cache"])));
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);

        var install = h.Executor.Contexts.Single(c => c.Step.Key == "install");
        Assert.Equal(@"C:\cache\tally.exe", install.StepResults["cache"]);
    }

    [Fact]
    public void Events_have_unique_increasing_sequence_numbers_and_carry_context()
    {
        using var h = new EngineHarness();
        h.Submit(Job("j1", Step("a"), Step("b", dependsOn: ["a"])));
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);

        var events = h.Sink.For("j1");
        Assert.Equal(events.Select(e => e.Sequence).OrderBy(s => s), events.Select(e => e.Sequence));
        Assert.Equal(events.Count, events.Select(e => e.EventId).Distinct().Count());
        Assert.Equal(ProvisioningEventTypes.JobAccepted, events.First().Type);
        Assert.Equal(ProvisioningEventTypes.JobSucceeded, events.Last().Type);
        Assert.All(events, e => Assert.Equal("sub-j1", e.Context!["subscriptionId"]));
        Assert.All(events, e => Assert.Equal("agent-test", e.AgentId));
        Assert.Contains(events, e => e.Type == ProvisioningEventTypes.StepSucceeded && e.ProgressKey == "progress_a");
    }

    [Fact]
    public void Update_is_deferred_while_a_step_runs()
    {
        using var h = new EngineHarness();
        var gate = new TaskCompletionSource<StepOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.On("a", (_, _) => gate.Task);

        h.Submit(Job("j1", Step("a"), Step("b", dependsOn: ["a"])));
        WaitUntil(() => h.Engine.RunningStepCount == 1, h.Engine);

        Assert.False(h.Engine.PrepareForUpdate());
        gate.SetResult(StepOutcome.Ok("ok"));
        WaitUntil(() => h.Engine.RunningStepCount == 0 && h.Store.GetSteps("j1").Single(s => s.StepKey == "a").State == ProvisioningStepStates.Succeeded, h.Engine);

        // while an update is pending no new step starts
        for (var i = 0; i < 5; i++)
        {
            h.Engine.Tick();
            Thread.Sleep(10);
        }

        Assert.DoesNotContain("b", h.Executor.Started);
        Assert.True(h.Engine.PrepareForUpdate());

        h.Engine.Resume();
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);
    }

    [Fact]
    public void Exec_step_sends_its_full_output_and_status_keeps_it()
    {
        using var h = new EngineHarness();
        var big = string.Join('\n', Enumerable.Range(1, 2000).Select(i => $"row {i} password=Secret{i}"));
        h.Executor.On("exec", (_, _) => Task.FromResult(new StepOutcome
        {
            Succeeded = true, Message = "Script completed.", Output = big, Stderr = null, ExitCode = 0, ExecResult = true, Retryable = false
        }));

        h.Submit(Job("j1", Step("exec", maxAttempts: 1, parameters: """{"script":"x","execCompatible":true}""")));
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);

        var succeeded = h.Sink.For("j1").Single(e => e.Type == ProvisioningEventTypes.StepSucceeded);
        Assert.Equal(big, succeeded.Output); // whole, not redacted: the backend parses it like before
        Assert.Equal("", succeeded.Stderr);
        Assert.Equal(0, succeeded.ExitCode);

        var step = h.Engine.GetJob("j1")!.Steps.Single();
        Assert.Equal(big, step.Output);
    }

    [Fact]
    public void Exec_step_failure_is_not_retried_and_carries_stderr()
    {
        using var h = new EngineHarness();
        var calls = 0;
        h.Executor.On("exec", (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new StepOutcome
            {
                Succeeded = false, Retryable = false, ReasonCode = ProvisioningReasonCodes.StepError, Message = "boom",
                Output = "partial", Stderr = "boom", ExecResult = true
            });
        });

        h.Submit(Job("j1", Step("exec", maxAttempts: 3, parameters: """{"script":"x","execCompatible":true}""")));
        h.WaitForState("j1", ProvisioningJobStates.Failed);

        Assert.Equal(1, calls);
        var failed = h.Sink.For("j1").Single(e => e.Type == ProvisioningEventTypes.StepFailed);
        Assert.Equal("partial", failed.Output);
        Assert.Equal("boom", failed.Stderr);
    }

    [Fact]
    public void Status_snapshot_lists_steps()
    {
        using var h = new EngineHarness();
        h.Submit(Job("j1", Step("a"), Step("b")));
        h.WaitForState("j1", ProvisioningJobStates.Succeeded);

        var job = h.Engine.GetJob("j1")!;
        Assert.Equal(ProvisioningJobStates.Succeeded, job.State);
        Assert.Equal(2, job.Steps.Count);
        Assert.Null(h.Engine.GetJob("nope"));
        Assert.False(h.Engine.Cancel("nope").Accepted);
    }
}
