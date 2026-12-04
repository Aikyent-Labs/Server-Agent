using System.Text.Json.Serialization;
using CloudOrc.TallyConnector.Outbox;

namespace CloudOrc.TallyConnector.Api;

public sealed record RegisterRequest(string ActivationCode, string MachineName, string ConnectorVersion);

public sealed record RegisterResponse(string? ConnectorId, string? Credential, string? OrganizationName);

public sealed record CompanyInfo(string Guid, string Name);

public sealed record HeartbeatRequest(IReadOnlyList<CompanyInfo> Companies, bool TallyReachable, int QueueDepth, string Version);

public sealed record EventToggle(string EventType, bool Enabled);

public sealed record ServerConfig
{
    public IReadOnlyList<EventToggle> Events { get; init; } = [];
    public string? CompanyGuid { get; init; }
    public int? PollSeconds { get; init; }

    public IReadOnlySet<string> EnabledEventTypes() =>
        Events.Where(e => e.Enabled && Domain.EventTypes.IsKnown(e.EventType)).Select(e => e.EventType).ToHashSet(StringComparer.Ordinal);
}

public sealed record HeartbeatResponse(ServerConfig? Config);

public sealed record EventDto(
    string EventType,
    string IdempotencyKey,
    string CompanyGuid,
    string VoucherGuid,
    long AlterId,
    DateTimeOffset OccurredAt,
    EventPayload Payload);

public sealed record EventsRequest(IReadOnlyList<EventDto> Events);

public sealed record EventResult(string? IdempotencyKey, string? Status);

public sealed record EventsResponse(IReadOnlyList<EventResult>? Results);

public sealed record PartyDto(string Name, string? Mobile);

public sealed record PartiesRequest(string CompanyGuid, IReadOnlyList<PartyDto> Parties);

public sealed record DocumentResponse(string? DocumentRef);

/// <summary>Outcome of one CloudOrc API call. StatusCode 0 = network error / timeout (no HTTP answer).</summary>
public sealed record ApiResult<T>(int StatusCode, T? Body, TimeSpan? RetryAfter, string? Error)
{
    [JsonIgnore]
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}
