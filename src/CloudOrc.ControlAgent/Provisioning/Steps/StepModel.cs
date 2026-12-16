using CloudOrc.Agent.Contracts.Provisioning;
using Microsoft.Extensions.Logging;

namespace CloudOrc.ControlAgent.Provisioning.Steps;

/// <summary>Everything a step needs. <see cref="CancellationToken"/> fires on timeout or job cancel.</summary>
public sealed class StepContext
{
    public required string JobId { get; init; }
    public required ProvisioningStepSpec Step { get; init; }
    public required int Attempt { get; init; }

    /// <summary>Folder for the installer cache (and other engine files).</summary>
    public required string WorkDirectory { get; init; }

    /// <summary>Result values of earlier steps, for {{step:KEY}} in scripts.</summary>
    public required IReadOnlyDictionary<string, string> StepResults { get; init; }

    public required ILogger Logger { get; init; }
}

public sealed class StepOutcome
{
    public required bool Succeeded { get; init; }

    /// <summary>false = retrying cannot help (bad input, hash mismatch, disk full): fail now.</summary>
    public bool Retryable { get; init; } = true;

    public string? ReasonCode { get; init; }
    public string? Message { get; init; }
    public string? Output { get; init; }

    /// <summary>Value later steps can use as {{step:KEY}}.</summary>
    public string? ResultValue { get; init; }

    /// <summary>Error stream text (execCompatible powershell steps).</summary>
    public string? Stderr { get; init; }

    /// <summary>Exit code the script asked for (execCompatible powershell steps).</summary>
    public int? ExitCode { get; init; }

    /// <summary>true = output/stderr are the full powershell-exec style result: kept whole and sent to the backend.</summary>
    public bool ExecResult { get; init; }

    public static StepOutcome Ok(string message, string? output = null, string? resultValue = null) =>
        new() { Succeeded = true, Message = message, Output = output, ResultValue = resultValue };

    public static StepOutcome Fail(string reasonCode, string message, bool retryable = true, string? output = null) =>
        new() { Succeeded = false, ReasonCode = reasonCode, Message = message, Retryable = retryable, Output = output };
}

public interface IStepExecutor
{
    string Kind { get; }

    Task<StepOutcome> ExecuteAsync(StepContext context, CancellationToken cancellationToken);
}

public sealed class StepExecutorRegistry(IEnumerable<IStepExecutor> executors)
{
    private readonly Dictionary<string, IStepExecutor> _byKind = executors.ToDictionary(e => e.Kind, StringComparer.Ordinal);

    public IStepExecutor? Find(string kind) => _byKind.GetValueOrDefault(kind);
}
