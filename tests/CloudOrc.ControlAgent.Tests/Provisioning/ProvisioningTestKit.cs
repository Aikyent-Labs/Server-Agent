using System.Collections.Concurrent;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Provisioning;
using CloudOrc.ControlAgent.Provisioning.Steps;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudOrc.ControlAgent.Tests.Provisioning;

/// <summary>Shared helpers: temp folders, specs, a scriptable fake executor and a recording event sink.</summary>
internal static class ProvisioningTestKit
{
    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static readonly JsonElement EmptyParameters = Json("{}");

    public static ProvisioningStepSpec Step(
        string key,
        string kind = ProvisioningStepKinds.PowerShell,
        string[]? dependsOn = null,
        string? slot = null,
        int? maxAttempts = null,
        int? timeoutSeconds = null,
        string[]? locks = null,
        bool optional = false,
        string? parameters = null) => new()
        {
            Key = key,
            Kind = kind,
            Label = key,
            ProgressKey = "progress_" + key,
            DependsOn = dependsOn?.ToList(),
            SlotClass = slot,
            MaxAttempts = maxAttempts,
            TimeoutSeconds = timeoutSeconds,
            Locks = locks?.ToList(),
            Optional = optional,
            Parameters = parameters is null ? EmptyParameters : Json(parameters)
        };

    public static ProvisioningJobSpec Job(string jobId, params ProvisioningStepSpec[] steps) =>
        Job(jobId, ProvisioningJobKinds.Customer, null, 0, steps);

    public static ProvisioningJobSpec Job(string jobId, string kind, string? customerKey, int priority, params ProvisioningStepSpec[] steps) => new()
    {
        JobId = jobId,
        Kind = kind,
        CustomerKey = customerKey,
        Priority = priority,
        Label = "test " + jobId,
        Context = new Dictionary<string, string> { ["subscriptionId"] = "sub-" + jobId },
        Steps = steps.ToList()
    };

    public static string Serialize(ProvisioningJobSpec spec) => JsonSerializer.Serialize(spec, ProvisioningProtocol.JsonOptions);

    public static void WaitUntil(Func<bool> condition, ProvisioningEngine? engine = null, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not reached in time.");
            }

            engine?.Tick();
            Thread.Sleep(15);
        }
    }
}

internal sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cloudorc-prov-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (Exception)
        {
            // best effort (SQLite may still hold the file a moment)
        }
    }
}

/// <summary>One executor for kind "powershell" whose behaviour per step key is set by the test.</summary>
internal sealed class ScriptedExecutor : IStepExecutor
{
    private readonly ConcurrentDictionary<string, Func<StepContext, CancellationToken, Task<StepOutcome>>> _behaviour = new();
    private int _concurrent;

    public string Kind => ProvisioningStepKinds.PowerShell;

    public ConcurrentQueue<string> Started { get; } = new();

    public ConcurrentQueue<StepContext> Contexts { get; } = new();

    public int MaxConcurrent { get; private set; }

    public void On(string key, Func<StepContext, CancellationToken, Task<StepOutcome>> behaviour) => _behaviour[key] = behaviour;

    public async Task<StepOutcome> ExecuteAsync(StepContext context, CancellationToken cancellationToken)
    {
        Started.Enqueue(context.Step.Key!);
        Contexts.Enqueue(context);
        var now = Interlocked.Increment(ref _concurrent);
        lock (this)
        {
            MaxConcurrent = Math.Max(MaxConcurrent, now);
        }

        try
        {
            return _behaviour.TryGetValue(context.Step.Key!, out var behaviour)
                ? await behaviour(context, cancellationToken)
                : StepOutcome.Ok("done");
        }
        finally
        {
            Interlocked.Decrement(ref _concurrent);
        }
    }
}

internal sealed class RecordingSink : IProvisioningEventSink
{
    public ConcurrentQueue<ProvisioningJobEvent> Events { get; } = new();

    public void Publish(ProvisioningJobEvent jobEvent) => Events.Enqueue(jobEvent);

    public List<ProvisioningJobEvent> For(string jobId) => Events.Where(e => e.JobId == jobId).ToList();
}

internal sealed class FakePressure : IServerPressure
{
    public ServerSnapshot? Snapshot { get; set; }

    public bool Installer { get; set; }

    public ServerSnapshot? Current() => Snapshot;

    public bool InstallerBusy() => Installer;

    public JsonElement? RawSnapshot() => null;

    public JsonElement? RawRecoveries() => null;
}

/// <summary>Engine + store on a temp folder, with a scripted executor.</summary>
internal sealed class EngineHarness : IDisposable
{
    private readonly TempDir _dir = new();

    public EngineHarness(Action<ProvisioningOptions>? configure = null, ProvisioningStore? sharedStore = null, ScriptedExecutor? executor = null)
    {
        Options = new ProvisioningOptions { RetryBackoffSeconds = [0], HeartbeatSeconds = 1 };
        configure?.Invoke(Options);
        Store = sharedStore ?? new ProvisioningStore(System.IO.Path.Combine(_dir.Path, "provisioning.db"), new PlainSpecProtector(), NullLogger<ProvisioningStore>.Instance);
        Executor = executor ?? new ScriptedExecutor();
        Engine = Create(Store, Executor);
    }

    public ProvisioningOptions Options { get; }

    public ProvisioningStore Store { get; }

    public ScriptedExecutor Executor { get; }

    public RecordingSink Sink { get; } = new();

    public FakePressure Pressure { get; } = new();

    public ResourceLocks Locks { get; } = new();

    public ProvisioningEngine Engine { get; private set; }

    public string WorkDirectory => _dir.Path;

    public ProvisioningEngine Create(ProvisioningStore store, ScriptedExecutor executor) => new(
        store,
        new StepExecutorRegistry([executor]),
        Sink,
        Pressure,
        Locks,
        Options,
        _dir.Path,
        "agent-test",
        TimeProvider.System,
        NullLogger<ProvisioningEngine>.Instance);

    public EngineReply Submit(ProvisioningJobSpec spec) => Engine.Submit(spec, ProvisioningTestKit.Serialize(spec));

    public string? JobState(string jobId) => Store.GetJob(jobId)?.State;

    public void WaitForState(string jobId, string state, int timeoutMs = 10_000) =>
        ProvisioningTestKit.WaitUntil(() => JobState(jobId) == state, Engine, timeoutMs);

    public void Dispose()
    {
        Engine.Dispose();
        Store.Dispose();
        _dir.Dispose();
    }
}
