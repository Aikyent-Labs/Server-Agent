using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Provisioning.Steps;
using CloudOrc.ControlAgent.Services;
using Microsoft.Extensions.Logging;

namespace CloudOrc.ControlAgent.Provisioning;

public sealed record ScriptRunResult(bool Completed, bool TimedOutOrCancelled, IReadOnlyList<string> Output, IReadOnlyList<string> Errors, int? ExitCode);

public interface IScriptRunner : IDisposable
{
    /// <param name="fresh">true = a new runspace used once (exactly like powershell-exec); false = pooled runspace.</param>
    Task<ScriptRunResult> RunAsync(string script, CancellationToken cancellationToken, bool fresh = false);
}

/// <summary>
/// Runs scripts in a pool of already-open runspaces (opening one costs ~1-2 s; a provisioning job runs many
/// scripts). After every script the runspace is reset (ResetRunspaceState: variables, preference, location -
/// NOT functions, aliases or StrictMode); a runspace whose script failed, timed out or was stopped is thrown
/// away and replaced. execCompatible scripts (today's backend scripts) always get a fresh runspace that is
/// used once, exactly like powershell-exec, so nothing of another script can change their result.
/// Same PowerShell SDK and host as the existing powershell-exec path.
/// </summary>
public sealed class RunspacePoolScriptRunner : IScriptRunner
{
    private readonly ConcurrentBag<PooledRunspace> _idle = new();
    private readonly SemaphoreSlim _slots;
    private readonly ILogger<RunspacePoolScriptRunner> _logger;
    private bool _disposed;

    public RunspacePoolScriptRunner(int size, ILogger<RunspacePoolScriptRunner> logger)
    {
        _slots = new SemaphoreSlim(Math.Max(1, size));
        _logger = logger;
    }

    public async Task<ScriptRunResult> RunAsync(string script, CancellationToken cancellationToken, bool fresh = false)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        PooledRunspace? pooled = null;
        var keep = false;
        try
        {
            pooled = !fresh && _idle.TryTake(out var idle) && idle.Runspace.RunspaceStateInfo.State == RunspaceState.Opened ? idle : Create();
            pooled.Host.ResetExitCode();

            var output = new List<string>();
            var errors = new List<string>();
            using var shell = PowerShell.Create();
            shell.Runspace = pooled.Runspace;
            shell.AddScript(script);

            var outputCollection = new PSDataCollection<PSObject>();
            outputCollection.DataAdded += (sender, args) =>
            {
                var item = ((PSDataCollection<PSObject>)sender!)[args.Index];
                lock (output)
                {
                    output.Add(item?.ToString() ?? string.Empty);
                }
            };
            shell.Streams.Error.DataAdded += (sender, args) =>
            {
                lock (errors)
                {
                    errors.Add(((PSDataCollection<ErrorRecord>)sender!)[args.Index].ToString());
                }
            };

            var asyncResult = shell.BeginInvoke<PSObject, PSObject>(null, outputCollection);

            void Stop()
            {
                try
                {
                    // Non-blocking: the caller (timeout / cancel) must never wait for a script that ignores stop,
                    // otherwise the engine cannot detect a hung step.
                    shell.BeginStop(null, null);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Ignoring an error while stopping a provisioning script.");
                }
            }

            var stopped = false;
            await using (cancellationToken.Register(() => { stopped = true; Stop(); }))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    stopped = true;
                    Stop();
                }

                try
                {
                    await Task.Factory.FromAsync(asyncResult, shell.EndInvoke).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    lock (errors)
                    {
                        errors.Add(ex.Message);
                    }
                }
            }

            var exitCode = pooled.Host.ExitCode;
            keep = !fresh && !stopped && errors.Count == 0 && exitCode is null or 0 && shell.InvocationStateInfo.State == PSInvocationState.Completed;
            return new ScriptRunResult(!stopped, stopped, output, errors, exitCode);
        }
        finally
        {
            if (pooled is not null)
            {
                if (keep && !_disposed && TryReset(pooled))
                {
                    _idle.Add(pooled);
                }
                else
                {
                    pooled.Runspace.Dispose();
                }
            }

            _slots.Release();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        while (_idle.TryTake(out var pooled))
        {
            pooled.Runspace.Dispose();
        }
    }

    private static PooledRunspace Create()
    {
        var host = new PowerShellCommandExecutor.ExitCodeCapturingHost();
        var runspace = RunspaceFactory.CreateRunspace(host);
        runspace.Open();
        return new PooledRunspace(runspace, host);
    }

    private bool TryReset(PooledRunspace pooled)
    {
        try
        {
            pooled.Runspace.ResetRunspaceState();
            return pooled.Runspace.RunspaceStateInfo.State == RunspaceState.Opened;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Runspace could not be reset; it is replaced.");
            return false;
        }
    }

    private sealed record PooledRunspace(Runspace Runspace, PowerShellCommandExecutor.ExitCodeCapturingHost Host);
}

/// <summary>
/// powershell: the backend's script for this step (today's provisioning logic, so the server ends up exactly
/// as today). Success = no error record and no non-zero exit code (or the optional success marker was printed).
/// {{step:KEY}} is replaced with an earlier step's result (e.g. the cached installer path), single quotes doubled
/// so it is safe inside a '...' PowerShell string.
/// </summary>
public sealed class PowerShellStep(IScriptRunner runner) : IStepExecutor
{
    public string Kind => ProvisioningStepKinds.PowerShell;

    public async Task<StepOutcome> ExecuteAsync(StepContext context, CancellationToken cancellationToken)
    {
        var p = ProvisioningSpecValidator.Parse<PowerShellStepParameters>(context.Step)!;
        if (p.ExecCompatible)
        {
            // Today's script exactly as powershell-exec runs it: no substitution, fresh runspace.
            return ExecOutcome(await runner.RunAsync(p.Script!, cancellationToken, fresh: true).ConfigureAwait(false));
        }

        var script = SubstituteStepResults(p.Script!, context.StepResults);
        if (script.Contains("{{step:", StringComparison.Ordinal))
        {
            return StepOutcome.Fail(ProvisioningReasonCodes.SpecInvalid, "The script uses {{step:...}} of a step that has no result.", retryable: false);
        }

        var result = await runner.RunAsync(script, cancellationToken).ConfigureAwait(false);

        var output = Tail(result.Output, result.Errors);

        if (result.TimedOutOrCancelled)
        {
            return StepOutcome.Fail(ProvisioningReasonCodes.StepTimeout, "The script was stopped (time limit or cancel).", output: output);
        }

        var markerSeen = !string.IsNullOrEmpty(p.SuccessMarker) && result.Output.Any(l => l.Contains(p.SuccessMarker, StringComparison.Ordinal));
        if (markerSeen || (result.Errors.Count == 0 && result.ExitCode is null or 0))
        {
            return StepOutcome.Ok("Script completed.", output, result.Output.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim());
        }

        var firstError = result.Errors.FirstOrDefault() ?? $"exit code {result.ExitCode}";
        return StepOutcome.Fail(ProvisioningReasonCodes.StepError, Trim(firstError, 500), output: output);
    }

    public static string SubstituteStepResults(string script, IReadOnlyDictionary<string, string> results)
    {
        if (!script.Contains("{{step:", StringComparison.Ordinal))
        {
            return script;
        }

        var sb = new StringBuilder(script);
        foreach (var (key, value) in results)
        {
            sb.Replace("{{step:" + key + "}}", value.Replace("'", "''", StringComparison.Ordinal));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Same verdict and text as the old powershell-exec command (PowerShellCommandExecutor + the backend's
    /// interpretAgentCommandResult): success = no error record; output = every line joined with \n;
    /// stderr = error records joined with a new line; the exit code is reported, not judged.
    /// </summary>
    internal static StepOutcome ExecOutcome(ScriptRunResult result)
    {
        var output = string.Join('\n', result.Output);
        if (output.Length > ProvisioningProtocol.MaxExecOutputChars)
        {
            output = output[..ProvisioningProtocol.MaxExecOutputChars];
        }

        var stderr = result.Errors.Count > 0 ? string.Join(Environment.NewLine, result.Errors) : null;
        if (stderr is { Length: > ProvisioningProtocol.MaxExecOutputChars })
        {
            stderr = stderr[..ProvisioningProtocol.MaxExecOutputChars];
        }

        if (result.TimedOutOrCancelled)
        {
            return new StepOutcome
            {
                Succeeded = false,
                Retryable = false,
                ReasonCode = ProvisioningReasonCodes.StepTimeout,
                Message = "The script was stopped (time limit or cancel).",
                Output = output,
                Stderr = stderr ?? "Timeout",
                ExitCode = result.ExitCode,
                ExecResult = true
            };
        }

        var ok = result.Errors.Count == 0;
        return new StepOutcome
        {
            Succeeded = ok,
            // an old-style script is not known to be safe to run twice: the backend decides about repeating it
            Retryable = false,
            ReasonCode = ok ? null : ProvisioningReasonCodes.StepError,
            Message = ok ? "Script completed." : Trim(result.Errors[0], 500),
            Output = output,
            Stderr = stderr,
            ExitCode = result.ExitCode,
            ExecResult = true
        };
    }

    private static string Tail(IReadOnlyList<string> output, IReadOnlyList<string> errors)
    {
        var text = string.Join('\n', output.TakeLast(40));
        if (errors.Count > 0)
        {
            text += "\n[errors]\n" + string.Join('\n', errors.Take(10));
        }

        return text.Length <= ProvisioningProtocol.MaxStepOutputChars ? text : text[^ProvisioningProtocol.MaxStepOutputChars..];
    }

    private static string Trim(string value, int max) => value.Length <= max ? value : value[..max];
}
