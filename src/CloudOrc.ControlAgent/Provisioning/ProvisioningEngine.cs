using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Provisioning.Steps;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CloudOrc.ControlAgent.Provisioning;

public sealed record EngineReply(bool Accepted, string? State, string? ReasonCode, string? Message);

/// <summary>
/// The Provisioning Engine: runs provisioning jobs on THIS server.
///
/// - Durable: a job and every step result are in provisioning.db before anything is reported; after an agent
///   restart / reboot / Watchdog recovery, running steps go back to pending and continue (steps are idempotent).
/// - Parallel with limits: steps take a FAST / NORMAL / HEAVY slot. Different customers' work runs side by side;
///   a user create never waits behind a Tally install. NORMAL shrinks to 1 when the Watchdog reports a busy server.
/// - Ordered: a step starts only when the steps it depends on succeeded; independent steps run in parallel.
/// - Fair: highest priority first, then round-robin across customers, then oldest.
/// - Safe: named locks (AppControl.ini, firewall, installer); installer steps also wait while msiexec is busy.
/// - Self-healing: a failed step is retried with backoff; a step that ignores its stop request is "hung" -> the
///   engine marks itself degraded and stops starting work, so the Watchdog restarts the service cleanly.
/// - Visible: every change is a durable event; every running job sends a heartbeat; the heartbeat file lets the
///   Watchdog see that the engine loop itself is alive.
/// </summary>
public sealed class ProvisioningEngine : BackgroundService
{
    private readonly ProvisioningStore _store;
    private readonly StepExecutorRegistry _executors;
    private readonly IProvisioningEventSink _events;
    private readonly IServerPressure _pressure;
    private readonly ResourceLocks _locks;
    private readonly ProvisioningOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ProvisioningEngine> _logger;
    private readonly EngineHeartbeatFile _heartbeatFile;
    private readonly string _workDirectory;
    private readonly string? _agentId;

    private readonly Lock _sync = new();
    private readonly Dictionary<string, JobRuntime> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RunningStep> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _inUse = new(StringComparer.Ordinal)
    {
        [ProvisioningSlotClasses.Fast] = 0,
        [ProvisioningSlotClasses.Normal] = 0,
        [ProvisioningSlotClasses.Heavy] = 0
    };
    private readonly Dictionary<string, long> _lastServed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _installerWaitSince = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private long _serveCounter;
    private bool _recovered;
    private bool _draining;
    private string? _drainReason;
    private DateTimeOffset? _updateDrainUntil;
    private bool _degraded;
    private string? _degradedReason;
    private DateTimeOffset? _degradedSince;

    /// <summary>A hung step tells the Watchdog to restart only when nothing else runs, or after this long at most.</summary>
    internal static readonly TimeSpan DegradedRestartMaxWait = TimeSpan.FromMinutes(30);
    private DateTimeOffset _lastHeartbeat = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;
    private readonly (int? Build, string? Name) _os = OsProfile.Detect();

    public ProvisioningEngine(
        ProvisioningStore store,
        StepExecutorRegistry executors,
        IProvisioningEventSink events,
        IServerPressure pressure,
        ResourceLocks locks,
        ProvisioningOptions options,
        string workDirectory,
        string? agentId,
        TimeProvider time,
        ILogger<ProvisioningEngine> logger)
    {
        _store = store;
        _executors = executors;
        _events = events;
        _pressure = pressure;
        _locks = locks;
        _options = options;
        _workDirectory = workDirectory;
        _agentId = agentId;
        _time = time;
        _logger = logger;
        _heartbeatFile = new EngineHeartbeatFile(Path.Combine(workDirectory, "engine-heartbeat.json"), logger);
    }

    /// <summary>Tests shrink step timeouts (seconds in the spec) to milliseconds.</summary>
    internal Func<int, TimeSpan> TimeoutFor { get; set; } = seconds => TimeSpan.FromSeconds(seconds);

    internal TimeSpan? HungGraceOverride { get; set; }

    public int RunningStepCount
    {
        get
        {
            lock (_sync)
            {
                return _running.Count;
            }
        }
    }

    public string HeartbeatFilePath => _heartbeatFile.FilePath;

    public void Wake() => _wake.Release();

    // ================================================================== commands

    public EngineReply Submit(ProvisioningJobSpec spec, string specJson)
    {
        var jobId = spec.JobId!;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(specJson)));
        lock (_sync)
        {
            EnsureRecovered();
            var existing = _store.GetJob(jobId);
            if (existing is not null)
            {
                var same = string.Equals(existing.SpecHash, hash, StringComparison.Ordinal);
                if (!ProvisioningJobStates.IsTerminal(existing.State))
                {
                    return same
                        ? new EngineReply(true, existing.State, null, "Job is already queued or running.")
                        : new EngineReply(false, existing.State, ProvisioningReasonCodes.JobConflict, "A different job with this id is still running.");
                }

                if (same && existing.State == ProvisioningJobStates.Succeeded)
                {
                    return new EngineReply(true, existing.State, null, "Job already succeeded; nothing to do.");
                }

                if (same && existing.HasSpec)
                {
                    return RetryLocked(existing);
                }
            }

            var now = _time.GetUtcNow();
            var job = new ProvisioningJobRow
            {
                JobId = jobId,
                Kind = spec.Kind!,
                SlotClass = string.IsNullOrEmpty(spec.SlotClass) ? ProvisioningSlotClasses.DefaultForJobKind(spec.Kind) : spec.SlotClass,
                Priority = spec.Priority,
                CustomerKey = string.IsNullOrWhiteSpace(spec.CustomerKey) ? jobId : spec.CustomerKey,
                Label = spec.Label,
                State = ProvisioningJobStates.Queued,
                SpecHash = hash,
                ContextJson = spec.Context is null ? null : JsonSerializer.Serialize(spec.Context, ProvisioningProtocol.JsonOptions),
                CreatedAt = now,
                HasSpec = true
            };
            var steps = spec.Steps.Select((s, i) => new ProvisioningStepRow
            {
                JobId = jobId,
                StepKey = s.Key!,
                Ordinal = i,
                Kind = s.Kind!,
                Label = s.Label,
                ProgressKey = s.ProgressKey,
                State = ProvisioningStepStates.Pending,
                // An exec-compatible script (today's backend scripts) is not known to be safe to run twice: one attempt.
                MaxAttempts = IsExecSpec(s) ? 1 : s.MaxAttempts ?? ProvisioningSpecValidator.DefaultMaxAttempts
            }).ToList();

            _store.InsertJob(job, specJson, steps);
            var runtime = new JobRuntime(job, spec, steps);
            _jobs[jobId] = runtime;
            Emit(runtime, ProvisioningEventTypes.JobAccepted, message: _draining ? $"Queued; the engine is draining ({_drainReason})." : "Queued.");
            _logger.LogInformation("Provisioning job {JobId} ({Kind}, {Steps} steps) accepted: {Label}", jobId, job.Kind, steps.Count, job.Label ?? "-");
        }

        Wake();
        return new EngineReply(true, ProvisioningJobStates.Queued, null, _draining ? "Queued; the engine is draining and starts it when resumed." : "Queued.");
    }

    public ProvisioningJobSnapshot? GetJob(string jobId)
    {
        var job = _store.GetJob(jobId);
        if (job is null)
        {
            return null;
        }

        return new ProvisioningJobSnapshot
        {
            JobId = job.JobId,
            Kind = job.Kind,
            Label = job.Label,
            State = job.State,
            Priority = job.Priority,
            CreatedAt = job.CreatedAt,
            StartedAt = job.StartedAt,
            EndedAt = job.EndedAt,
            CancelRequested = job.CancelRequested,
            ReasonCode = job.ReasonCode,
            Message = job.Message,
            Steps = _store.GetSteps(jobId).Select(s => new ProvisioningStepSnapshot
            {
                Key = s.StepKey,
                Kind = s.Kind,
                Label = s.Label,
                ProgressKey = s.ProgressKey,
                State = s.State,
                Attempts = s.Attempts,
                StartedAt = s.StartedAt,
                EndedAt = s.EndedAt,
                ReasonCode = s.ReasonCode,
                Message = s.Message,
                Output = s.Stderr is not null ? s.Output : null,
                Stderr = s.Stderr,
                ExitCode = s.ExitCode
            }).ToList()
        };
    }

    public EngineReply Cancel(string jobId)
    {
        lock (_sync)
        {
            EnsureRecovered();
            if (!_jobs.TryGetValue(jobId, out var job))
            {
                var stored = _store.GetJob(jobId);
                return stored is null
                    ? new EngineReply(false, null, ProvisioningReasonCodes.JobNotFound, "No such job on this server.")
                    : new EngineReply(true, stored.State, null, $"Job already {stored.State}.");
            }

            job.Row.CancelRequested = true;
            _store.UpdateJob(job.Row);
            SkipPendingSteps(job, ProvisioningReasonCodes.Cancelled, "Job cancelled.");
            TryFinalize(job);
        }

        Wake();
        return new EngineReply(true, ProvisioningJobStates.Running, null, "Cancel requested: no new step starts; a running step finishes first.");
    }

    public EngineReply Retry(string jobId)
    {
        lock (_sync)
        {
            EnsureRecovered();
            var job = _store.GetJob(jobId);
            if (job is null)
            {
                return new EngineReply(false, null, ProvisioningReasonCodes.JobNotFound, "No such job on this server.");
            }

            return RetryLocked(job);
        }
    }

    public void Drain(string? reason)
    {
        lock (_sync)
        {
            _draining = true;
            _drainReason = string.IsNullOrWhiteSpace(reason) ? "requested by CloudOrc" : reason;
        }

        _logger.LogInformation("Provisioning engine draining: {Reason}", _drainReason);
    }

    public void Resume()
    {
        lock (_sync)
        {
            _draining = false;
            _drainReason = null;
            _updateDrainUntil = null;
        }

        _logger.LogInformation("Provisioning engine resumed.");
        Wake();
    }

    /// <summary>
    /// Called by agent.update: true = nothing is running, the update may stop the service now. Otherwise no new step
    /// starts for 30 minutes (running steps finish, all jobs stay durable and continue after the update).
    /// </summary>
    public bool PrepareForUpdate()
    {
        lock (_sync)
        {
            if (_running.Count == 0)
            {
                // Idle: hold new steps briefly so nothing starts while the updater stops the service.
                // If the update never happens, work continues by itself after 5 minutes.
                _updateDrainUntil = _time.GetUtcNow().AddMinutes(5);
                return true;
            }

            // Busy: start nothing new for a while so the running steps finish and the next update attempt finds it
            // idle. Kept short: queued work (someone may wait for it) continues by itself after 10 minutes.
            _updateDrainUntil = _time.GetUtcNow().AddMinutes(10);
            return false;
        }
    }

    /// <summary>The update did not happen after all (rejected / download failed): new steps may start again.</summary>
    public void ReleaseUpdateHold()
    {
        lock (_sync)
        {
            _updateDrainUntil = null;
        }

        Wake();
    }

    public ProvisioningEngineSnapshot GetEngineSnapshot()
    {
        lock (_sync)
        {
            var capacity = EffectiveCapacity();
            return new ProvisioningEngineSnapshot
            {
                Enabled = true,
                Draining = _draining || UpdateDraining(),
                DrainReason = UpdateDraining() ? "agent update pending" : _drainReason,
                Degraded = _degraded,
                QueuedJobs = _jobs.Values.Count(j => j.Row.State == ProvisioningJobStates.Queued),
                RunningJobs = _jobs.Values.Count(j => j.Row.State == ProvisioningJobStates.Running),
                Slots =
                [
                    Slot(ProvisioningSlotClasses.Fast, _options.FastSlots, capacity),
                    Slot(ProvisioningSlotClasses.Normal, _options.NormalSlots, capacity),
                    Slot(ProvisioningSlotClasses.Heavy, _options.HeavySlots, capacity)
                ],
                RunningSteps = _running.Keys.ToList(),
                OsBuild = _os.Build,
                OsName = _os.Name,
                ServerSnapshot = _pressure.RawSnapshot(),
                WatchdogRecoveries = _pressure.RawRecoveries(),
                GeneratedAt = _time.GetUtcNow()
            };
        }
    }

    // ================================================================== loop

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        lock (_sync)
        {
            try
            {
                EnsureRecovered();
            }
            catch (Exception ex)
            {
                // Never let provisioning stop the whole agent service: unfinished jobs are lost to this run, the
                // backend settles them with provision.job.status / its own timeout.
                _recovered = true;
                _logger.LogError(ex, "Provisioning engine could not recover unfinished jobs; continuing without them.");
            }
        }

        _logger.LogInformation(
            "Provisioning engine started on {Os} (build {Build}). Slots fast={Fast} normal={Normal} heavy={Heavy}.",
            _os.Name ?? "?", _os.Build?.ToString() ?? "?", _options.FastSlots, _options.NormalSlots, _options.HeavySlots);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                // One bad tick (e.g. a locked database) must never stop the engine.
                _logger.LogError(ex, "Provisioning engine tick failed.");
            }

            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Shutdown: running steps are not awaited - they go back to pending on the next start (idempotent).
        _logger.LogInformation("Provisioning engine stopping; {Count} running step(s) resume after restart.", RunningStepCount);
    }

    /// <summary>One scheduling pass (public for tests).</summary>
    internal void Tick()
    {
        var now = _time.GetUtcNow();
        lock (_sync)
        {
            EnsureRecovered();
            while (TryStartOne(now))
            {
            }

            foreach (var job in _jobs.Values.ToList())
            {
                TryFinalize(job);
            }

            if (now - _lastHeartbeat >= TimeSpan.FromSeconds(Math.Max(1, _options.HeartbeatSeconds)))
            {
                _lastHeartbeat = now;
                foreach (var job in _jobs.Values.Where(j => j.Row.State == ProvisioningJobStates.Running))
                {
                    Emit(job, ProvisioningEventTypes.JobHeartbeat);
                }

                _heartbeatFile.Write(new ProvisioningEngineHeartbeat
                {
                    WrittenAt = now,
                    Pid = Environment.ProcessId,
                    RunningSteps = _running.Count,
                    QueuedJobs = _jobs.Values.Count(j => j.Row.State == ProvisioningJobStates.Queued),
                    Degraded = DegradedForWatchdog(now),
                    DegradedReason = _degradedReason
                });
            }
        }

        if (now - _lastPrune >= TimeSpan.FromMinutes(10))
        {
            _lastPrune = now;
            try
            {
                var (deleted, scrubbed) = _store.Prune(now.AddDays(-Math.Max(1, _options.RetentionDays)), now.AddHours(-Math.Max(1, _options.FailedSpecRetentionHours)));
                if (deleted + scrubbed > 0)
                {
                    _logger.LogInformation("Provisioning history pruned: {Deleted} old job(s) deleted, {Scrubbed} spec(s) wiped.", deleted, scrubbed);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Provisioning history prune failed.");
            }
        }
    }

    // ================================================================== scheduling (under _sync)

    private bool TryStartOne(DateTimeOffset now)
    {
        if (_degraded || UpdateDraining())
        {
            return false;
        }

        var capacity = EffectiveCapacity();
        var ordered = _jobs.Values
            .Where(j => !j.Row.CancelRequested && !ProvisioningJobStates.IsTerminal(j.Row.State))
            .Where(j => !(_draining && j.Row.State == ProvisioningJobStates.Queued))
            .OrderByDescending(j => j.Row.Priority)
            .ThenBy(j => _lastServed.GetValueOrDefault(j.Row.CustomerKey ?? j.Row.JobId))
            .ThenBy(j => j.Row.CreatedAt)
            .ToList();

        foreach (var job in ordered)
        {
            foreach (var step in job.Steps)
            {
                if (step.State != ProvisioningStepStates.Pending || _running.ContainsKey(RunKey(job, step)))
                {
                    continue;
                }

                var spec = job.SpecByKey[step.StepKey];
                var deps = spec.DependsOn ?? [];
                if (deps.Any(d => job.StepByKey[d].State is ProvisioningStepStates.Failed or ProvisioningStepStates.Skipped))
                {
                    MarkSkipped(job, step, ProvisioningReasonCodes.DependencyFailed, "Skipped: an earlier step it needs did not succeed.");
                    continue;
                }

                if (deps.Any(d => job.StepByKey[d].State != ProvisioningStepStates.Succeeded))
                {
                    continue;
                }

                if (step.NotBefore is { } notBefore && notBefore > now)
                {
                    continue;
                }

                var slot = string.IsNullOrEmpty(spec.SlotClass) ? job.Row.SlotClass : spec.SlotClass!;
                if (_inUse[slot] >= capacity[slot])
                {
                    continue;
                }

                var locks = spec.Locks ?? [];
                if (locks.Contains(ProvisioningLocks.Installer, StringComparer.OrdinalIgnoreCase) && InstallerMustWait(RunKey(job, step), now))
                {
                    continue;
                }

                if (!_locks.TryAcquireAll(locks, RunKey(job, step)))
                {
                    continue;
                }

                try
                {
                    Start(job, step, spec, slot, now);
                }
                catch (Exception ex)
                {
                    // provisioning.db write failed before the step was handed to a worker: undo, try again later.
                    var runKey = RunKey(job, step);
                    if (_running.Remove(runKey, out var started))
                    {
                        _inUse[started.Slot] = Math.Max(0, _inUse[started.Slot] - 1);
                        started.Cancellation.Dispose();
                    }

                    _locks.ReleaseAll(locks, runKey);
                    if (step.State == ProvisioningStepStates.Running)
                    {
                        step.State = ProvisioningStepStates.Pending;
                        step.Attempts = Math.Max(0, step.Attempts - 1);
                    }

                    step.NotBefore = now.AddSeconds(30);
                    _logger.LogError(ex, "Provisioning step {Step} could not start; retrying in 30 s.", runKey);
                    return false;
                }

                return true;
            }
        }

        return false;
    }

    private bool InstallerMustWait(string runKey, DateTimeOffset now)
    {
        if (!_pressure.InstallerBusy())
        {
            _installerWaitSince.Remove(runKey);
            return false;
        }

        if (!_installerWaitSince.TryGetValue(runKey, out var since))
        {
            _installerWaitSince[runKey] = now;
            _logger.LogInformation("Step {Step} waits: another Windows Installer install is running.", runKey);
            return true;
        }

        // Never wait forever on a stuck msiexec: after the limit the step runs and its own result decides.
        return now - since < TimeSpan.FromSeconds(_options.InstallerBusyMaxWaitSeconds);
    }

    private void Start(JobRuntime job, ProvisioningStepRow step, ProvisioningStepSpec spec, string slot, DateTimeOffset now)
    {
        var runKey = RunKey(job, step);
        _installerWaitSince.Remove(runKey);
        _lastServed[job.Row.CustomerKey ?? job.Row.JobId] = ++_serveCounter;

        if (job.Row.State == ProvisioningJobStates.Queued)
        {
            job.Row.State = ProvisioningJobStates.Running;
            job.Row.StartedAt ??= now;
            _store.UpdateJob(job.Row);
            Emit(job, ProvisioningEventTypes.JobStarted);
        }

        step.State = ProvisioningStepStates.Running;
        step.Attempts++;
        step.StartedAt = now;
        step.EndedAt = null;
        step.NotBefore = null;
        step.ReasonCode = null;
        step.Message = null;
        _store.UpdateStep(step);
        Emit(job, ProvisioningEventTypes.StepStarted, step);

        var results = job.Steps
            .Where(s => s.State == ProvisioningStepStates.Succeeded && s.ResultValue is not null)
            .ToDictionary(s => s.StepKey, s => s.ResultValue!, StringComparer.Ordinal);
        var running = new RunningStep(job.Row.JobId, step.StepKey, slot, spec.Locks ?? [], new CancellationTokenSource());
        _running[runKey] = running;
        _inUse[slot]++;

        var context = new StepContext
        {
            JobId = job.Row.JobId,
            Step = spec,
            Attempt = step.Attempts,
            WorkDirectory = _workDirectory,
            StepResults = results,
            Logger = _logger
        };
        var timeout = TimeoutFor(spec.TimeoutSeconds ?? ProvisioningSpecValidator.DefaultTimeoutSeconds);
        _ = Task.Run(() => RunStepAsync(running, context, timeout));
    }

    private async Task RunStepAsync(RunningStep running, StepContext context, TimeSpan timeout)
    {
        var executor = _executors.Find(context.Step.Kind!);
        StepOutcome outcome;
        var hung = false;
        if (executor is null)
        {
            outcome = StepOutcome.Fail(ProvisioningReasonCodes.StepError, $"Step kind '{context.Step.Kind}' is not available on this agent.", retryable: false);
        }
        else
        {
            var work = Task.Run(() => SafeExecuteAsync(executor, context, running.Cancellation.Token));
            Task finished;
            using (var timerStop = new CancellationTokenSource())
            {
                // The timer is stopped as soon as the step ends (no timer left alive for the whole time limit).
                finished = await Task.WhenAny(work, Task.Delay(timeout, _time, timerStop.Token)).ConfigureAwait(false);
                timerStop.Cancel();
            }

            if (finished == work)
            {
                outcome = await work.ConfigureAwait(false);
            }
            else
            {
                // On another thread: a stop callback that blocks (a script ignoring stop) must not keep this
                // method from reaching the hung check below.
                _ = Task.Run(() =>
                {
                    try
                    {
                        running.Cancellation.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                });
                var grace = HungGraceOverride ?? TimeSpan.FromSeconds(Math.Max(1, _options.HungGraceSeconds));
                finished = await Task.WhenAny(work, Task.Delay(grace, _time)).ConfigureAwait(false);
                if (finished == work)
                {
                    var late = await work.ConfigureAwait(false);
                    outcome = late.Succeeded
                        ? late
                        : late.ExecResult
                            ? new StepOutcome
                            {
                                Succeeded = false,
                                Retryable = false,
                                ReasonCode = ProvisioningReasonCodes.StepTimeout,
                                Message = $"Step did not finish within {timeout.TotalSeconds:F0}s and was stopped.",
                                Output = late.Output,
                                Stderr = string.IsNullOrEmpty(late.Stderr) ? "Timeout" : late.Stderr,
                                ExitCode = late.ExitCode,
                                ExecResult = true
                            }
                            : StepOutcome.Fail(ProvisioningReasonCodes.StepTimeout, $"Step did not finish within {timeout.TotalSeconds:F0}s and was stopped.", output: late.Output);
                }
                else
                {
                    hung = true;
                    outcome = StepOutcome.Fail(ProvisioningReasonCodes.StepHung,
                        "Step did not stop after its time limit; the agent restarts to recover (the Watchdog does this automatically).",
                        retryable: false);
                }
            }
        }

        if (IsExecSpec(context.Step))
        {
            outcome = AsExecOutcome(outcome);
        }

        lock (_sync)
        {
            Complete(running, outcome, hung);
        }

        Wake();
    }

    /// <summary>
    /// An execCompatible step always ends as a powershell-exec style result, also when the engine stopped it (time
    /// limit, hung, crash): never retried, error text in stderr, output kept whole.
    /// </summary>
    internal static StepOutcome AsExecOutcome(StepOutcome outcome)
    {
        if (outcome.ExecResult && (outcome.Succeeded || !outcome.Retryable))
        {
            return outcome;
        }

        return new StepOutcome
        {
            Succeeded = outcome.Succeeded,
            Retryable = false,
            ReasonCode = outcome.ReasonCode,
            Message = outcome.Message,
            Output = outcome.Output ?? string.Empty,
            Stderr = string.IsNullOrEmpty(outcome.Stderr) ? (outcome.Succeeded ? string.Empty : outcome.Message ?? "Script failed") : outcome.Stderr,
            ExitCode = outcome.ExitCode,
            ExecResult = true
        };
    }

    private static async Task<StepOutcome> SafeExecuteAsync(IStepExecutor executor, StepContext context, CancellationToken cancellationToken)
    {
        try
        {
            return await executor.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StepOutcome.Fail(ProvisioningReasonCodes.StepTimeout, "Step was stopped.");
        }
        catch (UnauthorizedAccessException ex)
        {
            return StepOutcome.Fail(ProvisioningReasonCodes.StepError, $"Access denied: {ex.Message}", retryable: false);
        }
        catch (Exception ex)
        {
            return StepOutcome.Fail(ProvisioningReasonCodes.StepError, ex.Message);
        }
    }

    private void Complete(RunningStep running, StepOutcome outcome, bool hung)
    {
        var runKey = running.JobId + "/" + running.StepKey;
        _running.Remove(runKey);
        _inUse[running.Slot] = Math.Max(0, _inUse[running.Slot] - 1);
        if (!hung)
        {
            running.Cancellation.Dispose(); // a hung step's stop may still be running on another thread
        }

        if (hung)
        {
            // Keep its locks: the hung work may still touch those files until the process restarts.
            _degraded = true;
            _degradedSince ??= _time.GetUtcNow();
            _degradedReason = $"step {runKey} did not stop";
            _logger.LogError("Provisioning step {Step} is hung; engine degraded, waiting for a restart.", runKey);
        }
        else
        {
            _locks.ReleaseAll(running.Locks, runKey);
        }

        if (!_jobs.TryGetValue(running.JobId, out var job) || !job.StepByKey.TryGetValue(running.StepKey, out var step))
        {
            return;
        }

        var now = _time.GetUtcNow();
        step.Message = Cap(SecretRedactor.Redact(outcome.Message), 1000);
        if (outcome.ExecResult)
        {
            // powershell-exec compatible: the backend parses this output exactly as before, so it is kept whole.
            step.Output = outcome.Output;
            step.Stderr = outcome.Stderr ?? string.Empty; // non-null marks an exec result (status read without the spec)
            step.ExitCode = outcome.ExitCode;
        }
        else
        {
            step.Output = Cap(SecretRedactor.Redact(outcome.Output), ProvisioningProtocol.MaxStepOutputChars);
        }

        step.ReasonCode = outcome.Succeeded ? null : outcome.ReasonCode;

        if (outcome.Succeeded)
        {
            step.State = ProvisioningStepStates.Succeeded;
            step.EndedAt = now;
            step.ResultValue = outcome.ResultValue;
            _store.UpdateStep(step);
            Emit(job, ProvisioningEventTypes.StepSucceeded, step, durationMs: Duration(step, now));
            _logger.LogInformation("Provisioning {Job}/{Step} succeeded in {Ms} ms: {Message}", job.Row.JobId, step.StepKey, Duration(step, now), step.Message);
        }
        else if (outcome.Retryable && step.Attempts < step.MaxAttempts && !job.Row.CancelRequested)
        {
            var backoff = _options.RetryBackoffSeconds.Length == 0
                ? 0
                : _options.RetryBackoffSeconds[Math.Min(step.Attempts - 1, _options.RetryBackoffSeconds.Length - 1)];
            step.State = ProvisioningStepStates.Pending;
            step.NotBefore = now.AddSeconds(Math.Max(0, backoff));
            step.EndedAt = now;
            _store.UpdateStep(step);
            Emit(job, ProvisioningEventTypes.StepRetrying, step, durationMs: Duration(step, now));
            _logger.LogWarning("Provisioning {Job}/{Step} attempt {Attempt}/{Max} failed ({Reason}); retrying in {Backoff}s: {Message}",
                job.Row.JobId, step.StepKey, step.Attempts, step.MaxAttempts, outcome.ReasonCode, backoff, step.Message);
        }
        else
        {
            step.State = ProvisioningStepStates.Failed;
            step.EndedAt = now;
            _store.UpdateStep(step);
            Emit(job, ProvisioningEventTypes.StepFailed, step, durationMs: Duration(step, now));
            _logger.LogError("Provisioning {Job}/{Step} failed after {Attempt} attempt(s) ({Reason}): {Message}",
                job.Row.JobId, step.StepKey, step.Attempts, outcome.ReasonCode, step.Message);
        }

        TryFinalize(job);
    }

    private void TryFinalize(JobRuntime job)
    {
        if (ProvisioningJobStates.IsTerminal(job.Row.State) || job.Steps.Any(s => _running.ContainsKey(RunKey(job, s))))
        {
            return;
        }

        if (job.Row.CancelRequested)
        {
            SkipPendingSteps(job, ProvisioningReasonCodes.Cancelled, "Job cancelled.");
        }
        else if (job.Steps.Any(s => !ProvisioningStepStates.IsTerminal(s.State)))
        {
            // Pending steps whose dependency failed are skipped by the scheduler; anything else is still to run.
            var blocked = job.Steps.Where(s => s.State == ProvisioningStepStates.Pending).ToList();
            if (blocked.Count == 0 || blocked.Any(s => !DependencyFailed(job, s)))
            {
                return;
            }

            foreach (var s in blocked)
            {
                MarkSkipped(job, s, ProvisioningReasonCodes.DependencyFailed, "Skipped: an earlier step it needs did not succeed.");
            }
        }

        var now = _time.GetUtcNow();
        var firstFailure = job.Steps.FirstOrDefault(s => s.State == ProvisioningStepStates.Failed && !job.SpecByKey[s.StepKey].Optional)
                           ?? job.Steps.FirstOrDefault(s => s.State == ProvisioningStepStates.Skipped && !job.SpecByKey[s.StepKey].Optional && !job.Row.CancelRequested);
        string type;
        if (job.Row.CancelRequested)
        {
            job.Row.State = ProvisioningJobStates.Cancelled;
            job.Row.ReasonCode = ProvisioningReasonCodes.Cancelled;
            job.Row.Message = "Cancelled.";
            type = ProvisioningEventTypes.JobCancelled;
        }
        else if (firstFailure is not null)
        {
            job.Row.State = ProvisioningJobStates.Failed;
            job.Row.ReasonCode = firstFailure.ReasonCode ?? ProvisioningReasonCodes.StepError;
            job.Row.Message = $"Step '{firstFailure.Label ?? firstFailure.StepKey}' failed: {firstFailure.Message}";
            type = ProvisioningEventTypes.JobFailed;
        }
        else
        {
            job.Row.State = ProvisioningJobStates.Succeeded;
            job.Row.ReasonCode = null;
            job.Row.Message = "All steps done.";
            type = ProvisioningEventTypes.JobSucceeded;
        }

        job.Row.EndedAt = now;
        _store.UpdateJob(job.Row);
        Emit(job, type, durationMs: job.Row.StartedAt is { } started ? (long)(now - started).TotalMilliseconds : null);
        if (job.Row.State == ProvisioningJobStates.Succeeded)
        {
            _store.ScrubSpec(job.Row.JobId); // passwords / scripts are not needed any more
        }

        _jobs.Remove(job.Row.JobId);
        _logger.LogInformation("Provisioning job {JobId} {State}: {Message}", job.Row.JobId, job.Row.State, job.Row.Message);
    }

    private static bool DependencyFailed(JobRuntime job, ProvisioningStepRow step) =>
        (job.SpecByKey[step.StepKey].DependsOn ?? []).Any(d =>
            job.StepByKey[d].State is ProvisioningStepStates.Failed or ProvisioningStepStates.Skipped || DependencyFailed(job, job.StepByKey[d]));

    private void SkipPendingSteps(JobRuntime job, string reason, string message)
    {
        foreach (var step in job.Steps.Where(s => s.State == ProvisioningStepStates.Pending))
        {
            MarkSkipped(job, step, reason, message);
        }
    }

    private void MarkSkipped(JobRuntime job, ProvisioningStepRow step, string reason, string message)
    {
        step.State = ProvisioningStepStates.Skipped;
        step.ReasonCode = reason;
        step.Message = message;
        step.EndedAt = _time.GetUtcNow();
        _store.UpdateStep(step);
        Emit(job, ProvisioningEventTypes.StepSkipped, step);
    }

    private EngineReply RetryLocked(ProvisioningJobRow stored)
    {
        if (!ProvisioningJobStates.IsTerminal(stored.State))
        {
            return new EngineReply(true, stored.State, null, "Job is already queued or running.");
        }

        if (stored.State == ProvisioningJobStates.Succeeded)
        {
            return new EngineReply(true, stored.State, null, "Job already succeeded; nothing to retry.");
        }

        var specJson = stored.HasSpec ? _store.ReadSpec(stored.JobId) : null;
        var spec = specJson is null ? null : JsonSerializer.Deserialize<ProvisioningJobSpec>(specJson, ProvisioningProtocol.JsonOptions);
        if (spec is null)
        {
            return new EngineReply(false, stored.State, ProvisioningReasonCodes.JobNotFound, "The job's details were already removed from this server; send the job again.");
        }

        var steps = _store.GetSteps(stored.JobId).ToList();
        foreach (var step in steps.Where(s => s.State is ProvisioningStepStates.Failed or ProvisioningStepStates.Skipped or ProvisioningStepStates.Running))
        {
            step.State = ProvisioningStepStates.Pending;
            step.Attempts = 0;
            step.NotBefore = null;
            step.ReasonCode = null;
            step.Message = null;
            step.EndedAt = null;
            _store.UpdateStep(step);
        }

        stored.State = ProvisioningJobStates.Queued;
        stored.CancelRequested = false;
        stored.EndedAt = null;
        stored.ReasonCode = null;
        stored.Message = null;
        _store.UpdateJob(stored);

        var runtime = new JobRuntime(stored, spec, steps);
        _jobs[stored.JobId] = runtime;
        Emit(runtime, ProvisioningEventTypes.JobAccepted, message: "Retry: failed steps run again, finished steps are kept.");
        _wake.Release();
        return new EngineReply(true, ProvisioningJobStates.Queued, null, "Retry queued: failed steps run again, finished steps are kept.");
    }

    /// <summary>First call after start: load unfinished jobs; a step that was running when the agent stopped runs again.</summary>
    private void EnsureRecovered()
    {
        if (_recovered)
        {
            return;
        }

        _recovered = true;
        foreach (var row in _store.ListActiveJobs())
        {
            try
            {
                RecoverJob(row);
            }
            catch (Exception ex)
            {
                // One unreadable job never blocks the others (or the agent).
                _logger.LogError(ex, "Provisioning job {JobId} could not be recovered after a restart.", row.JobId);
                try
                {
                    row.State = ProvisioningJobStates.Failed;
                    row.ReasonCode = ProvisioningReasonCodes.StateUnavailable;
                    row.Message = "The job could not be read back after a restart; send it again.";
                    row.EndedAt = _time.GetUtcNow();
                    _store.UpdateJob(row);
                }
                catch (Exception inner)
                {
                    _logger.LogWarning(inner, "Could not mark provisioning job {JobId} failed.", row.JobId);
                }
            }
        }

        if (_jobs.Count > 0)
        {
            _logger.LogInformation("Provisioning engine recovered {Count} unfinished job(s).", _jobs.Count);
        }
    }

    private void RecoverJob(ProvisioningJobRow row)
    {
        {
            ProvisioningJobSpec? spec = null;
            try
            {
                var json = row.HasSpec ? _store.ReadSpec(row.JobId) : null;
                spec = json is null ? null : JsonSerializer.Deserialize<ProvisioningJobSpec>(json, ProvisioningProtocol.JsonOptions);
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException)
            {
                _logger.LogError(ex, "Provisioning job {JobId} could not be read back.", row.JobId);
            }

            var steps = _store.GetSteps(row.JobId).ToList();
            if (spec is null)
            {
                row.State = ProvisioningJobStates.Failed;
                row.ReasonCode = ProvisioningReasonCodes.StateUnavailable;
                row.Message = "The job's details could not be read back after a restart; send it again.";
                row.EndedAt = _time.GetUtcNow();
                _store.UpdateJob(row);
                return;
            }

            var runtime = new JobRuntime(row, spec, steps);
            var interrupted = 0;
            var failedByRestart = new List<ProvisioningStepRow>();
            foreach (var step in steps.Where(s => s.State == ProvisioningStepStates.Running))
            {
                interrupted++;
                var again = step.Attempts < step.MaxAttempts;
                step.EndedAt = _time.GetUtcNow();
                step.ReasonCode = ProvisioningReasonCodes.AgentRestarted;
                step.Message = again
                    ? "The agent restarted while this step was running; it runs again."
                    : "The agent restarted while this step was running; it is not run again (single attempt).";
                step.State = again ? ProvisioningStepStates.Pending : ProvisioningStepStates.Failed;
                if (!again && runtime.SpecByKey.TryGetValue(step.StepKey, out var stepSpec) && IsExecSpec(stepSpec))
                {
                    step.Stderr = step.Message; // exec result for the backend: failed, with the reason as error text
                }

                _store.UpdateStep(step);
                if (!again)
                {
                    failedByRestart.Add(step);
                }
            }

            _jobs[row.JobId] = runtime;
            if (row.State == ProvisioningJobStates.Running)
            {
                Emit(runtime, ProvisioningEventTypes.JobResumed,
                    message: interrupted > 0 ? $"Agent restarted; {interrupted} interrupted step(s) found." : "Agent restarted; continuing.");
            }

            foreach (var step in failedByRestart)
            {
                Emit(runtime, ProvisioningEventTypes.StepFailed, step);
            }
        }
    }

    /// <summary>
    /// Degraded (a step did not stop) means "restart me" to the Watchdog. Not while other steps still run (a
    /// restart would cut them, e.g. another customer's Tally install) - unless that takes longer than the max wait.
    /// </summary>
    private bool DegradedForWatchdog(DateTimeOffset now) =>
        _degraded && (_running.Count == 0 || (_degradedSince is { } since && now - since >= DegradedRestartMaxWait));

    // ================================================================== helpers

    private Dictionary<string, int> EffectiveCapacity()
    {
        var snapshot = _pressure.Current();
        var busy = snapshot is not null
                   && ((snapshot.CpuPercent is { } cpu && cpu >= _options.BusyCpuPercent)
                       || (snapshot.AvailableMemoryMb is { } mem && mem < _options.BusyAvailableMemoryMb));
        var normal = Math.Max(1, _options.NormalSlots);
        return new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [ProvisioningSlotClasses.Fast] = Math.Max(1, _options.FastSlots),
            [ProvisioningSlotClasses.Normal] = busy ? 1 : normal,
            [ProvisioningSlotClasses.Heavy] = Math.Max(1, _options.HeavySlots)
        };
    }

    private ProvisioningSlotUsage Slot(string cls, int configured, Dictionary<string, int> capacity) => new()
    {
        Class = cls,
        Capacity = Math.Max(1, configured),
        EffectiveCapacity = capacity[cls],
        InUse = _inUse[cls]
    };

    private bool UpdateDraining() => _updateDrainUntil is { } until && until > _time.GetUtcNow();

    private void Emit(JobRuntime job, string type, ProvisioningStepRow? step = null, string? message = null, long? durationMs = null)
    {
        try
        {
            var sequence = _store.NextSequence(job.Row.JobId);
            _events.Publish(new ProvisioningJobEvent
            {
                EventId = $"{job.Row.JobId}:{sequence}",
                JobId = job.Row.JobId,
                Sequence = sequence,
                Type = type,
                AgentId = _agentId,
                At = _time.GetUtcNow(),
                JobState = job.Row.State,
                StepKey = step?.StepKey,
                ProgressKey = step?.ProgressKey,
                StepState = step?.State,
                Attempt = step?.Attempts,
                ReasonCode = step?.ReasonCode ?? (step is null ? job.Row.ReasonCode : null),
                Message = message ?? step?.Message ?? (step is null ? job.Row.Message : null),
                Output = step is not null && IsExec(job, step)
                    ? (type is ProvisioningEventTypes.StepSucceeded or ProvisioningEventTypes.StepFailed ? step.Output : null)
                    : (type is ProvisioningEventTypes.StepFailed or ProvisioningEventTypes.StepRetrying ? step?.Output : null),
                Stderr = step is not null && IsExec(job, step) && type is ProvisioningEventTypes.StepSucceeded or ProvisioningEventTypes.StepFailed ? step?.Stderr : null,
                ExitCode = step is not null && IsExec(job, step) && type is ProvisioningEventTypes.StepSucceeded or ProvisioningEventTypes.StepFailed ? step?.ExitCode : null,
                DurationMs = durationMs,
                StepsDone = job.Steps.Count(s => s.State == ProvisioningStepStates.Succeeded),
                StepsTotal = job.Steps.Count,
                RunningSteps = type == ProvisioningEventTypes.JobHeartbeat
                    ? job.Steps.Where(s => _running.ContainsKey(RunKey(job, s))).Select(s => s.StepKey).ToList()
                    : null,
                Context = job.Context
            });
        }
        catch (Exception ex)
        {
            // The state is already in provisioning.db; the backend can still ask with provision.job.status.
            _logger.LogWarning(ex, "Could not queue provisioning event {Type} for job {JobId}.", type, job.Row.JobId);
        }
    }

    private static bool IsExec(JobRuntime job, ProvisioningStepRow step) =>
        job.SpecByKey.TryGetValue(step.StepKey, out var spec) && IsExecSpec(spec);

    internal static bool IsExecSpec(ProvisioningStepSpec spec) =>
        spec.Kind == ProvisioningStepKinds.PowerShell
        && spec.Parameters.ValueKind == JsonValueKind.Object
        && spec.Parameters.TryGetProperty("execCompatible", out var flag)
        && flag.ValueKind == JsonValueKind.True;

    private static long? Duration(ProvisioningStepRow step, DateTimeOffset now) =>
        step.StartedAt is { } started ? (long)(now - started).TotalMilliseconds : null;

    private static string RunKey(JobRuntime job, ProvisioningStepRow step) => job.Row.JobId + "/" + step.StepKey;

    private static string? Cap(string? value, int max) => value is null || value.Length <= max ? value : value[^max..];

    public override void Dispose()
    {
        _wake.Dispose();
        base.Dispose();
    }

    private sealed class JobRuntime
    {
        public JobRuntime(ProvisioningJobRow row, ProvisioningJobSpec spec, List<ProvisioningStepRow> steps)
        {
            Row = row;
            Steps = steps;
            StepByKey = steps.ToDictionary(s => s.StepKey, StringComparer.Ordinal);
            SpecByKey = spec.Steps.ToDictionary(s => s.Key!, StringComparer.Ordinal);
            Context = string.IsNullOrEmpty(row.ContextJson)
                ? spec.Context
                : JsonSerializer.Deserialize<Dictionary<string, string>>(row.ContextJson, ProvisioningProtocol.JsonOptions);
        }

        public ProvisioningJobRow Row { get; }
        public List<ProvisioningStepRow> Steps { get; }
        public Dictionary<string, ProvisioningStepRow> StepByKey { get; }
        public Dictionary<string, ProvisioningStepSpec> SpecByKey { get; }
        public Dictionary<string, string>? Context { get; }
    }

    private sealed record RunningStep(string JobId, string StepKey, string Slot, IReadOnlyCollection<string> Locks, CancellationTokenSource Cancellation);
}
