using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Configuration;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Provisioning;

/// <summary>
/// provision.job.submit: validate the whole job, store it durably, return at once ("queued"). Progress comes as
/// job events. Re-sending the same jobId with the same content never runs it twice (durable inbox + spec hash).
/// </summary>
public sealed class ProvisionJobSubmitHandler(ProvisioningEngine engine, ProvisioningOptions options, IOptions<ControlAgentOptions> controlOptions)
    : ITypedCommandHandler
{
    public string CommandType => ProvisioningCommandTypes.Submit;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var specJson = ReadParametersJson(context.RawJson);
        if (specJson is null)
        {
            return Reject(ProvisioningReasonCodes.SpecInvalid, "parameters (the job) are missing.");
        }

        if (specJson.Length > ProvisioningProtocol.MaxSpecChars)
        {
            return Reject(ProvisioningReasonCodes.SpecInvalid, $"The job is larger than {ProvisioningProtocol.MaxSpecChars} characters.");
        }

        var spec = JsonSerializer.Deserialize<ProvisioningJobSpec>(specJson, ProvisioningProtocol.JsonOptions);
        var scriptsAllowed = options.AllowScriptSteps && controlOptions.Value.PowerShellExecEnabled;
        var check = ProvisioningSpecValidator.Validate(spec, scriptsAllowed, options.MaxScriptChars);
        if (!check.Ok)
        {
            return Reject(check.ReasonCode!, check.Message!);
        }

        var reply = engine.Submit(spec!, specJson);
        return Task.FromResult(new TypedCommandAcceptance
        {
            Accepted = reply.Accepted,
            JobId = spec!.JobId,
            ReasonCode = reply.ReasonCode,
            Message = reply.Message,
            Data = new { state = reply.State }
        });
    }

    /// <summary>The exact parameter text: signed "parametersJson" when present, else the "parameters" object.</summary>
    internal static string? ReadParametersJson(string rawJson)
    {
        using var document = JsonDocument.Parse(rawJson);
        var root = document.RootElement;
        if (root.TryGetProperty("parametersJson", out var signed) && signed.ValueKind == JsonValueKind.String)
        {
            return signed.GetString();
        }

        return root.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
            ? parameters.GetRawText()
            : null;
    }

    internal static Task<TypedCommandAcceptance> Reject(string reasonCode, string message) =>
        Task.FromResult(TypedCommandDispatcher.Rejected(reasonCode, message));
}

/// <summary>provision.job.status: the job and every step, read from provisioning.db.</summary>
public sealed class ProvisionJobStatusHandler(ProvisioningEngine engine) : ITypedCommandHandler
{
    public string CommandType => ProvisioningCommandTypes.Status;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var jobId = context.Parameters<ProvisioningJobRef>()?.JobId;
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return ProvisionJobSubmitHandler.Reject(ProvisioningReasonCodes.SpecInvalid, "jobId is required.");
        }

        var snapshot = engine.GetJob(jobId);
        return Task.FromResult(snapshot is null
            ? new TypedCommandAcceptance { Accepted = false, JobId = jobId, ReasonCode = ProvisioningReasonCodes.JobNotFound, Message = "No such job on this server." }
            : new TypedCommandAcceptance { Accepted = true, JobId = jobId, Message = snapshot.State, Data = snapshot });
    }
}

public sealed class ProvisionJobCancelHandler(ProvisioningEngine engine) : ITypedCommandHandler
{
    public string CommandType => ProvisioningCommandTypes.Cancel;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken) =>
        Reply(context, engine.Cancel);

    internal static Task<TypedCommandAcceptance> Reply(TypedCommandContext context, Func<string, EngineReply> action)
    {
        var jobId = context.Parameters<ProvisioningJobRef>()?.JobId;
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return ProvisionJobSubmitHandler.Reject(ProvisioningReasonCodes.SpecInvalid, "jobId is required.");
        }

        var reply = action(jobId);
        return Task.FromResult(new TypedCommandAcceptance
        {
            Accepted = reply.Accepted,
            JobId = jobId,
            ReasonCode = reply.ReasonCode,
            Message = reply.Message,
            Data = new { state = reply.State }
        });
    }
}

public sealed class ProvisionJobRetryHandler(ProvisioningEngine engine) : ITypedCommandHandler
{
    public string CommandType => ProvisioningCommandTypes.Retry;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken) =>
        ProvisionJobCancelHandler.Reply(context, engine.Retry);
}

public sealed class ProvisionEngineStatusHandler(ProvisioningEngine engine) : ITypedCommandHandler
{
    public string CommandType => ProvisioningCommandTypes.EngineStatus;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken) =>
        Task.FromResult(new TypedCommandAcceptance { Accepted = true, Data = engine.GetEngineSnapshot() });
}

public sealed class ProvisionEngineDrainHandler(ProvisioningEngine engine) : ITypedCommandHandler
{
    public string CommandType => ProvisioningCommandTypes.Drain;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        engine.Drain(context.Parameters<ProvisioningDrainParameters>()?.Reason);
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = "Draining: queued jobs wait, running jobs finish.", Data = engine.GetEngineSnapshot() });
    }
}

public sealed class ProvisionEngineResumeHandler(ProvisioningEngine engine) : ITypedCommandHandler
{
    public string CommandType => ProvisioningCommandTypes.Resume;

    public Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        engine.Resume();
        return Task.FromResult(new TypedCommandAcceptance { Accepted = true, Message = "Resumed.", Data = engine.GetEngineSnapshot() });
    }
}
