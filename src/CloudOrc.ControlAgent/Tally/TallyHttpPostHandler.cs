using System.IO.Compression;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Identity;
using CloudOrc.Agent.Contracts.Tally;
using CloudOrc.ControlAgent.Commands;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>
/// tally.http.post (Integration Bridge): validate (spec §3) → one bounded HTTP POST to 127.0.0.1:&lt;port&gt; →
/// typed result in TypedCommandAcceptance.data. Replaces the per-call PowerShell script: no process start, no
/// base64-in-stdout, no 32 000-character script limit, and the agent never runs code for Tally.
///
/// Runs inside <see cref="TypedCommandDispatcher"/>, so the command is already ECDSA-verified (when the agent
/// holds the backend key) and recorded in the durable inbox: a redelivered commandId replays the stored result
/// and Tally is never called twice for one command (a voucher import must not be duplicated).
/// </summary>
public sealed class TallyHttpPostHandler : ITypedCommandHandler, IInboxResultCompactor
{
    private readonly TallyRequestValidator _validator;
    private readonly TallyPortAllowlist _ports;
    private readonly TallyHttpGateway _gateway;
    private readonly AgentIdentity _identity;
    private readonly TimeProvider _time;
    private readonly ILogger<TallyHttpPostHandler> _logger;
    private readonly byte[]? _hmacKey;
    private readonly bool _allowUnsignedWithKey;
    private readonly int _inboxBodyRetainBytes;
    private readonly TallyGatewayLog? _log;

    public TallyHttpPostHandler(
        TallyRequestValidator validator,
        TallyPortAllowlist ports,
        TallyHttpGateway gateway,
        AgentIdentity identity,
        TimeProvider time,
        IOptions<TallyGatewayOptions> options,
        ILogger<TallyHttpPostHandler> logger,
        TallyGatewayLog? log = null)
    {
        _log = log;
        _validator = validator;
        _ports = ports;
        _gateway = gateway;
        _identity = identity;
        _time = time;
        _logger = logger;
        _hmacKey = TallyRequestValidator.ParseKey(options.Value.CommandHmacKey);
        _allowUnsignedWithKey = options.Value.AllowUnsignedWhenKeyConfigured;
        _inboxBodyRetainBytes = Math.Max(0, options.Value.InboxBodyRetainBytes);
        if (!string.IsNullOrWhiteSpace(options.Value.CommandHmacKey) && _hmacKey is null)
        {
            logger.LogWarning("TallyGateway:CommandHmacKey is set but unusable (needs >= 32 bytes, base64 or hex); per-request signatures are NOT checked.");
        }
    }

    public string CommandType => TallyCommandTypes.HttpPost;

    public async Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        TallyHttpPostResult result;
        using (var parameters = ReadParameters(context.RawJson))
        {
            var validation = _validator.Validate(parameters.RootElement, new TallyValidationContext(
                _identity.ServerId,
                context.CommandId,
                _time.GetUtcNow().ToUnixTimeSeconds(),
                _ports.IsAllowed,
                _hmacKey,
                _allowUnsignedWithKey));

            if (!validation.Ok)
            {
                _logger.LogWarning("Refused tally.http.post {CommandId}: {Code}", context.CommandId, validation.Code);
                result = new TallyHttpPostResult
                {
                    Ok = false,
                    Error = new TallyHttpPostError { Code = validation.Code!, Message = validation.Message, Phase = TallyErrorPhases.Queue },
                    QueueWaitMs = 0,
                    BytesSent = 0,
                    BytesReceived = 0,
                    Port = TryPort(parameters.RootElement),
                    AgentVersion = _identity.AgentVersion
                };
                _log?.Write(new TallyGatewayLogEntry
                {
                    Timestamp = _time.GetUtcNow(),
                    Event = "refused",
                    CommandId = context.CommandId,
                    CommandType = context.CommandType,
                    Port = result.Port,
                    Result = validation.Code,
                    Phase = TallyErrorPhases.Queue,
                    Message = validation.Message,
                    LatencyMs = 0,
                    AgentVersion = _identity.AgentVersion
                });
            }
            else
            {
                var request = validation.Request!;
                var info = new TallyCallInfo(context.CommandId, context.CommandType, TallyRequestCompany.Read(request.Body, request.ContentType));
                result = await _gateway.PostAsync(request, cancellationToken, waitForSlot: true, info).ConfigureAwait(false);
                if (request.AcceptEncoding == TallyBodyEncodings.Gzip)
                {
                    result = GzipBody(result);
                }

                _logger.LogDebug(
                    "tally.http.post {CommandId} port={Port} ok={Ok} status={Status} {Latency}ms truncated={Truncated} code={Code} phase={Phase}",
                    context.CommandId, request.Port, result.Ok, result.HttpStatus, result.LatencyMs, result.Truncated, result.Error?.Code, result.Error?.Phase);
            }
        }

        return new TypedCommandAcceptance
        {
            Accepted = result.Ok,
            ReasonCode = result.Error?.Code,
            Message = result.Error?.Message,
            Data = result
        };
    }

    /// <summary>
    /// What the durable inbox keeps for a redelivered commandId. A large body is dropped (a 2 MiB answer must
    /// not sit in SQLite for 30 days): the replay then reports AGENT_ERROR "result not retained" - the backend
    /// treats that as a failed call (re-reads with a NEW command; a write is verified in Tally first), so Tally
    /// is still never called twice for the same command.
    /// </summary>
    public TypedCommandAcceptance CompactForInbox(TypedCommandAcceptance acceptance)
    {
        if (acceptance.Data is not TallyHttpPostResult { BodyBase64: { } body } result || body.Length * 3L / 4 <= _inboxBodyRetainBytes)
        {
            return acceptance;
        }

        var compact = TallyHttpPostResult.Fail(
            TallyErrorCodes.AgentError,
            $"Result already delivered once (HTTP {result.HttpStatus}, {result.LatencyMs} ms); the body was not retained for replay.",
            result.LatencyMs);
        return new TypedCommandAcceptance { Accepted = false, ReasonCode = compact.Error!.Code, Message = compact.Error.Message, Data = compact };
    }

    /// <summary>Bodies smaller than this are sent raw (gzip would not pay for its own header + CPU).</summary>
    public const int GzipMinBytes = 1024;

    /// <summary>
    /// Compress the body (spec §10.6). Tally XML compresses ~8-15x, so a 2 MiB answer travels as ~200 KB over the
    /// WebSocket. bodySha256 stays the hash of the DECODED bytes, so the backend verifies what Tally actually sent.
    /// Only applied when it makes the payload smaller.
    /// </summary>
    public static TallyHttpPostResult GzipBody(TallyHttpPostResult result)
    {
        if (!result.Ok || result.BodyBase64 is not { } b64 || result.BodyEncoding is not null)
        {
            return result;
        }

        var raw = Convert.FromBase64String(b64);
        if (raw.Length < GzipMinBytes)
        {
            return result;
        }

        using var buffer = new MemoryStream(raw.Length / 4);
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(raw);
        }

        if (buffer.Length >= raw.Length)
        {
            return result;
        }

        return new TallyHttpPostResult
        {
            Ok = result.Ok,
            HttpStatus = result.HttpStatus,
            LatencyMs = result.LatencyMs,
            Truncated = result.Truncated,
            BodyBase64 = Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length),
            BodySha256 = result.BodySha256,
            BodyEncoding = TallyBodyEncodings.Gzip,
            QueueWaitMs = result.QueueWaitMs,
            BytesSent = result.BytesSent,
            BytesReceived = result.BytesReceived,
            Port = result.Port,
            InFlight = result.InFlight,
            AgentVersion = result.AgentVersion,
            Timings = result.Timings
        };
    }

    private static int? TryPort(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("port", out var p) && p.TryGetInt32(out var port) ? port : null;

    /// <summary>The signed "parametersJson" text when present (exactly what was signature-checked), else "parameters".</summary>
    public static JsonDocument ReadParameters(string rawJson)
    {
        using var envelope = JsonDocument.Parse(rawJson);
        var root = envelope.RootElement;
        if (root.TryGetProperty("parametersJson", out var signed) && signed.ValueKind == JsonValueKind.String)
        {
            return JsonDocument.Parse(signed.GetString()!);
        }

        return root.TryGetProperty("parameters", out var p) ? JsonDocument.Parse(p.GetRawText()) : JsonDocument.Parse("null");
    }
}
