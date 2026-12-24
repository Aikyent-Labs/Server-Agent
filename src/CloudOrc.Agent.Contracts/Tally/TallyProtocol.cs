using System.Text.Json.Serialization;

namespace CloudOrc.Agent.Contracts.Tally;

/// <summary>
/// Typed Tally HTTP command (Integration Bridge). Instead of running a PowerShell script for every Tally call,
/// the backend sends "POST these bytes to 127.0.0.1:&lt;port&gt;" and the Control Agent performs exactly one bounded
/// HTTP call. Wire strings and validation rules MUST match the backend:
/// backend/src/modules/integrationBridge/tally/tally.agentCommand.js and
/// docs/integration-bridge/AGENT_TYPED_COMMAND_SPEC.md (Cloude_Website repo).
/// </summary>
public static partial class TallyCommandTypes
{
    public const string HttpPost = "tally.http.post";

    /// <summary>Every tally.* command the agent handles: the gateway (here) + the hosted connector (TallyContracts.cs).</summary>
    public static bool IsTally(string? commandType) => commandType is HttpPost or Apply or Remove;
}

public static partial class TallyCapabilities
{
    /// <summary>Advertised in HELLO (backend server/agentProtocol.js reads "&lt;command&gt;@&lt;v&gt;").</summary>
    public const string HttpPostV1 = "tally.http.post@1";

    /// <summary>The agent gzips large response bodies when the request carries acceptEncoding:"gzip".</summary>
    public const string HttpPostGzipV1 = "tally.http.post.gzip@1";

    /// <summary>The agent pushes TALLY_INVENTORY messages (loaded companies + AlterIDs per Tally instance).</summary>
    public const string InventoryV1 = "tally.inventory@1";

    /// <summary>
    /// Failure results carry error.phase / error.detail and the call diagnostics (queueWaitMs, bytesSent,
    /// bytesReceived, port, inFlight, agentVersion, timings). All fields are optional and additive to v1.
    /// </summary>
    public const string HttpPostDiagV1 = "tally.http.post.diag@1";

    /// <summary>agent.logs.tail: the last lines of the agent's tally-gateway log (read-only, allowlisted).</summary>
    public const string LogsTailV1 = "agent.logs.tail@1";
}

/// <summary>Where a tally.http.post spent its time when it failed (error.phase).</summary>
public static class TallyErrorPhases
{
    /// <summary>Waiting for the agent's own per-port gate / total slot. Nothing was sent to Tally.</summary>
    public const string Queue = "queue";

    /// <summary>The cheap "List of Companies" health request sent before a company-scoped data request.</summary>
    public const string Ping = "ping";

    /// <summary>Opening the TCP connection to 127.0.0.1:port. Nothing was sent to Tally.</summary>
    public const string Connect = "connect";

    /// <summary>Writing the request. Tally may have received part or all of it.</summary>
    public const string Send = "send";

    /// <summary>Request fully sent; waiting for the first byte of the answer.</summary>
    public const string FirstByte = "first_byte";

    /// <summary>Answer started; reading the rest of it.</summary>
    public const string Read = "read";
}

/// <summary>error.detail: a finer reason inside an error code.</summary>
public static class TallyErrorDetails
{
    /// <summary>AGENT_ERROR: the company named in SVCURRENTCOMPANY is not open in TallyPrime (nothing was sent).</summary>
    public const string CompanyNotLoaded = "COMPANY_NOT_LOADED";

    /// <summary>TALLY_TIMEOUT: the health ping got no answer (TallyPrime frozen, usually a dialog box).</summary>
    public const string TallyNotResponding = "TALLY_NOT_RESPONDING";

    /// <summary>TALLY_TIMEOUT: TallyPrime answers the health ping but not this request.</summary>
    public const string RequestNotAnswered = "REQUEST_NOT_ANSWERED";

    /// <summary>TALLY_TIMEOUT: Tally closed the connection before a complete answer.</summary>
    public const string ConnectionClosed = "CONNECTION_CLOSED";

    /// <summary>TALLY_TIMEOUT: the call outlived timeoutSec + StuckGraceSec; the agent aborted the socket.</summary>
    public const string StuckCallAborted = "STUCK_CALL_ABORTED";

    /// <summary>AGENT_ERROR: the Control Agent is stopping; the call was abandoned.</summary>
    public const string AgentStopping = "AGENT_STOPPING";

    /// <summary>AGENT_ERROR: Tally answered something that is not HTTP/1.x.</summary>
    public const string BadResponse = "BAD_RESPONSE";
}

/// <summary>Unsolicited agent → backend messages of the Tally feature.</summary>
public static class TallyMessageTypes
{
    public const string Inventory = "TALLY_INVENTORY";
}

/// <summary>Response body encodings (spec §10.6). Absent = raw bytes.</summary>
public static class TallyBodyEncodings
{
    public const string Gzip = "gzip";
}

/// <summary>Error codes of the typed result (spec §3/§4). The backend maps them in parseTypedResult.</summary>
public static class TallyErrorCodes
{
    public const string UnsupportedCommand = "UNSUPPORTED_COMMAND";
    public const string InvalidParameters = "INVALID_PARAMETERS";
    public const string HostNotAllowed = "HOST_NOT_ALLOWED";
    public const string PortNotAllowed = "PORT_NOT_ALLOWED";
    public const string BodyTooLarge = "BODY_TOO_LARGE";
    public const string Sha256Mismatch = "SHA256_MISMATCH";
    public const string SignatureInvalid = "SIGNATURE_INVALID";
    public const string Expired = "EXPIRED";
    public const string Replayed = "REPLAYED";
    public const string TallyUnreachable = "TALLY_UNREACHABLE";
    public const string TallyTimeout = "TALLY_TIMEOUT";
    public const string ResponseTooLarge = "RESPONSE_TOO_LARGE";
    public const string Busy = "TALLY_BUSY";
    public const string AgentError = "AGENT_ERROR";
}

public static class TallyLimits
{
    public const int Version = 1;
    public const int MaxRequestBytes = 64 * 1024;
    public const int MaxResponseBytes = 2 * 1024 * 1024;
    public const int MinTimeoutSec = 5;
    public const int MaxTimeoutSec = 300;
    public const int MinPort = 1024;
    public const int MaxPort = 65535;

    /// <summary>Clock skew tolerated on issuedAt (spec §3 rule 8).</summary>
    public const int IssuedAtSkewSec = 60;
}

/// <summary>Content types a Tally request may declare (first = the XML default). Same list as TALLY_CONTENT_TYPES.</summary>
public static class TallyContentTypes
{
    public const string Xml = "text/xml;charset=utf-8";

    public static readonly IReadOnlyList<string> Allowed = [Xml, "application/json", "application/json;charset=utf-8"];
}

/// <summary>parameters of a tally.http.post command (spec §2). Unknown keys are refused by the validator.</summary>
public sealed class TallyHttpPostParameters
{
    [JsonPropertyName("v")] public int? V { get; init; }

    [JsonPropertyName("host")] public string? Host { get; init; }

    [JsonPropertyName("port")] public int? Port { get; init; }

    [JsonPropertyName("bodyBase64")] public string? BodyBase64 { get; init; }

    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }

    [JsonPropertyName("timeoutSec")] public int? TimeoutSec { get; init; }

    [JsonPropertyName("maxResponseBytes")] public int? MaxResponseBytes { get; init; }

    [JsonPropertyName("issuedAt")] public long? IssuedAt { get; init; }

    [JsonPropertyName("expiresAt")] public long? ExpiresAt { get; init; }

    [JsonPropertyName("nonce")] public string? Nonce { get; init; }

    [JsonPropertyName("contentType")] public string? ContentType { get; init; }

    [JsonPropertyName("headers")] public Dictionary<string, string>? Headers { get; init; }

    [JsonPropertyName("acceptEncoding")] public string? AcceptEncoding { get; init; }

    [JsonPropertyName("signature")] public string? Signature { get; init; }
}

public sealed class TallyHttpPostError
{
    [JsonPropertyName("code")] public required string Code { get; init; }

    [JsonPropertyName("message")] public string? Message { get; init; }

    /// <summary>queue | ping | connect | send | first_byte | read (<see cref="TallyErrorPhases"/>). Optional (diag@1).</summary>
    [JsonPropertyName("phase")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; init; }

    /// <summary>Finer reason, e.g. COMPANY_NOT_LOADED (<see cref="TallyErrorDetails"/>). Optional (diag@1).</summary>
    [JsonPropertyName("detail")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Detail { get; init; }

    /// <summary>Company named in the request (SVCURRENTCOMPANY / svCurrentCompany), when the agent could read it.</summary>
    [JsonPropertyName("company")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Company { get; init; }

    /// <summary>Whether that company was open in TallyPrime at the last company-list read (null = unknown).</summary>
    [JsonPropertyName("companyLoaded")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CompanyLoaded { get; init; }

    /// <summary>The health ping before this request answered (null = no ping was sent).</summary>
    [JsonPropertyName("pingOk")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PingOk { get; init; }
}

/// <summary>Per-phase timings of one call in milliseconds (diag@1). Absent phases were not reached.</summary>
public sealed class TallyCallTimings
{
    [JsonPropertyName("queueMs")] public long QueueMs { get; init; }

    [JsonPropertyName("pingMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? PingMs { get; init; }

    [JsonPropertyName("connectMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ConnectMs { get; init; }

    [JsonPropertyName("sendMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SendMs { get; init; }

    [JsonPropertyName("firstByteMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? FirstByteMs { get; init; }

    [JsonPropertyName("readMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ReadMs { get; init; }
}

/// <summary>Typed result (spec §4), carried in TypedCommandAcceptance.data.</summary>
public sealed class TallyHttpPostResult
{
    [JsonPropertyName("v")] public int V { get; init; } = TallyLimits.Version;

    [JsonPropertyName("ok")] public bool Ok { get; init; }

    [JsonPropertyName("httpStatus")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HttpStatus { get; init; }

    [JsonPropertyName("latencyMs")] public long LatencyMs { get; init; }

    [JsonPropertyName("truncated")] public bool Truncated { get; init; }

    [JsonPropertyName("bodyBase64")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BodyBase64 { get; init; }

    /// <summary>SHA-256 (lower hex) of the DECODED body - the bytes Tally sent.</summary>
    [JsonPropertyName("bodySha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BodySha256 { get; init; }

    /// <summary>"gzip" when bodyBase64 holds gzip-compressed bytes; absent for raw bytes.</summary>
    [JsonPropertyName("bodyEncoding")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BodyEncoding { get; init; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TallyHttpPostError? Error { get; init; }

    // ---- diag@1: optional, additive call diagnostics (absent on results of older agents) ----

    /// <summary>Time spent waiting for the agent's own per-port gate before anything was sent.</summary>
    [JsonPropertyName("queueWaitMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? QueueWaitMs { get; init; }

    /// <summary>Bytes written to Tally (request line + headers + body), ping excluded.</summary>
    [JsonPropertyName("bytesSent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? BytesSent { get; init; }

    /// <summary>Bytes read from Tally (status line + headers + body), ping excluded.</summary>
    [JsonPropertyName("bytesReceived")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? BytesReceived { get; init; }

    [JsonPropertyName("port")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Port { get; init; }

    /// <summary>Calls in flight on this port when this one finished (itself included).</summary>
    [JsonPropertyName("inFlight")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? InFlight { get; init; }

    [JsonPropertyName("agentVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentVersion { get; init; }

    [JsonPropertyName("timings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TallyCallTimings? Timings { get; init; }

    public static TallyHttpPostResult Fail(string code, string? message, long latencyMs = 0) =>
        new() { Ok = false, Error = new TallyHttpPostError { Code = code, Message = message }, LatencyMs = latencyMs };
}

/// <summary>
/// TALLY_INVENTORY (agent → backend, unsolicited): what every running Tally on this server has loaded, with the
/// AlterID high-water marks. Sent when anything changes, on (re)connect, and as a heartbeat. The backend uses it to
/// pull a company only when its data actually changed, and to see a restore (AlterIDs going down).
/// </summary>
public sealed class TallyInventoryMessage
{
    [JsonPropertyName("type")] public string Type { get; init; } = TallyMessageTypes.Inventory;

    [JsonPropertyName("v")] public int V { get; init; } = 1;

    [JsonPropertyName("agentId")] public required string AgentId { get; init; }

    [JsonPropertyName("serverId")] public required string ServerId { get; init; }

    [JsonPropertyName("timestamp")] public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Increases with every message of this agent process (backend drops older/duplicate ones).</summary>
    [JsonPropertyName("seq")] public long Seq { get; init; }

    /// <summary>STARTUP | CHANGE | HEARTBEAT.</summary>
    [JsonPropertyName("reason")] public required string Reason { get; init; }

    [JsonPropertyName("instances")] public IReadOnlyList<TallyInventoryInstance> Instances { get; init; } = [];
}

public static class TallyInventoryReasons
{
    public const string Startup = "STARTUP";
    public const string Change = "CHANGE";
    public const string Heartbeat = "HEARTBEAT";
}

public sealed class TallyInventoryInstance
{
    [JsonPropertyName("port")] public int Port { get; init; }

    [JsonPropertyName("processId")] public int ProcessId { get; init; }

    [JsonPropertyName("sessionId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SessionId { get; init; }

    [JsonPropertyName("processName")] public string? ProcessName { get; init; }

    /// <summary>File/product version of the Tally executable that owns the port (null = unknown).</summary>
    [JsonPropertyName("productVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProductVersion { get; init; }

    /// <summary>Tally answered the company-list request this round.</summary>
    [JsonPropertyName("reachable")] public bool Reachable { get; init; }

    /// <summary>
    /// The company-list XML request was answered with a parseable XML envelope this round, over the SAME HTTP path
    /// the data commands use (a broken data path can no longer look healthy).
    /// </summary>
    [JsonPropertyName("answersXml")] public bool AnswersXml { get; init; }

    /// <summary>Port busy this round: companies are the last known values.</summary>
    [JsonPropertyName("stale")] public bool Stale { get; init; }

    [JsonPropertyName("latencyMs")] public long LatencyMs { get; init; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }

    /// <summary>More companies than the cap: the list is incomplete.</summary>
    [JsonPropertyName("capped")] public bool Capped { get; init; }

    [JsonPropertyName("companies")] public IReadOnlyList<TallyInventoryCompany> Companies { get; init; } = [];
}

public sealed class TallyInventoryCompany
{
    [JsonPropertyName("name")] public required string Name { get; init; }

    [JsonPropertyName("guid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Guid { get; init; }

    [JsonPropertyName("startingFrom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StartingFrom { get; init; }

    [JsonPropertyName("booksFrom")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BooksFrom { get; init; }

    /// <summary>Highest master AlterID (AltMstId).</summary>
    [JsonPropertyName("altMstId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AltMstId { get; init; }

    /// <summary>Highest voucher AlterID (AltVchId).</summary>
    [JsonPropertyName("altVchId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AltVchId { get; init; }
}

/// <summary>
/// Server-mode Tally Agent token over the agent's own authenticated WebSocket (Aiky Fusion §12): the CloudOrc server
/// sends TALLY_LINK {requestId, token}; the backend answers TALLY_LINK_ACK {requestId, ok, code, message, serverName}.
/// The backend may also push an unsolicited ACK (requestId null), e.g. when the token is revoked in the portal.
/// </summary>
public static class TallyLinkMessageTypes
{
    public const string Link = "TALLY_LINK";
    public const string Ack = "TALLY_LINK_ACK";
}

public sealed class TallyLinkMessage
{
    [JsonPropertyName("type")] public string Type { get; init; } = TallyLinkMessageTypes.Link;
    [JsonPropertyName("requestId")] public required string RequestId { get; init; }
    [JsonPropertyName("token")] public required string Token { get; init; }
}

public sealed class TallyLinkAck
{
    [JsonPropertyName("type")] public string? Type { get; init; }
    [JsonPropertyName("requestId")] public string? RequestId { get; init; }
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("code")] public string? Code { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
    [JsonPropertyName("serverName")] public string? ServerName { get; init; }
}
