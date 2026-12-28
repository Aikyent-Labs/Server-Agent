using System.Text.Json.Serialization;
using CloudOrc.TallyConnector.Outbox;

namespace CloudOrc.TallyConnector.Api;

public sealed record RegisterRequest(string ActivationCode, string MachineName, string ConnectorVersion);

public sealed record RegisterResponse(string? ConnectorId, string? Credential, string? OrganizationName);

public sealed record CompanyInfo(string Guid, string Name);

/// <summary>TallyPort / TallyIssue / TallyUser: hosted-server discovery (null on a single-user machine).</summary>
public sealed record HeartbeatRequest(
    IReadOnlyList<CompanyInfo> Companies,
    bool TallyReachable,
    int QueueDepth,
    string Version,
    int? TallyPort = null,
    string? TallyIssue = null,
    string? TallyUser = null);

public sealed record EventToggle(string EventType, bool Enabled);

public sealed record ServerConfig
{
    public IReadOnlyList<EventToggle> Events { get; init; } = [];
    public string? CompanyGuid { get; init; }

    /// <summary>Every company the customer chose (one or more). Wins over <see cref="CompanyGuid"/>; empty/null = use CompanyGuid.</summary>
    public IReadOnlyList<string>? CompanyGuids { get; init; }

    public int? PollSeconds { get; init; }

    /// <summary>Hosted server: the customer's Windows users whose Tally the connector reads (null = keep the local setting).</summary>
    public IReadOnlyList<string>? TallyWindowsUsers { get; init; }

    /// <summary>CloudOrc accepts Tally's own invoice print (null/false: an older CloudOrc, or printing switched off there).</summary>
    public bool? TallyPrint { get; init; }

    /// <summary>Event types (e.g. tally.sales_invoice.created.v1) whose message carries the invoice PDF.</summary>
    public IReadOnlyList<string>? DocumentEvents { get; init; }

    /// <summary>AikyDoc is on for this customer: send sales / purchase invoices and credit / debit notes as business records.</summary>
    public bool? DocRecords { get; init; }

    /// <summary>Whether to send Tally's own print for this event type.</summary>
    public bool PrintsFor(string eventType) =>
        TallyPrint == true && DocumentEvents is { Count: > 0 } list && list.Contains(eventType, StringComparer.Ordinal);

    /// <summary>Whether vouchers of this Tally company are read: a chosen company, or every company when none is chosen.</summary>
    public bool WatchesCompany(string companyGuid)
    {
        var chosen = CompanyGuids?.Where(g => !string.IsNullOrWhiteSpace(g)).ToList();
        if (chosen is { Count: > 0 })
        {
            return chosen.Any(g => string.Equals(g, companyGuid, StringComparison.OrdinalIgnoreCase));
        }

        return string.IsNullOrWhiteSpace(CompanyGuid) || string.Equals(companyGuid, CompanyGuid, StringComparison.OrdinalIgnoreCase);
    }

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

/// <summary>AikyDoc business record: one Tally voucher (RecordType sales_invoice / purchase_invoice / credit_note / debit_note).</summary>
public sealed record DocRecordDto(
    string VoucherGuid,
    long AlterId,
    string RecordType,
    string? Number,
    string? Date,
    decimal? Amount,
    string? PartyName,
    string? PartyGstin,
    // true = cancelled / optional in Tally: CloudOrc removes the record from AikySpace (it must not be matched any more)
    bool Cancelled = false);

public sealed record DocRecordsRequest(string CompanyGuid, string CompanyName, IReadOnlyList<DocRecordDto> Vouchers);

public sealed record PartiesRequest(string CompanyGuid, IReadOnlyList<PartyDto> Parties);

public sealed record DocumentResponse(string? DocumentRef);

/// <summary>Outcome of one CloudOrc API call. StatusCode 0 = network error / timeout (no HTTP answer).</summary>
public sealed record ApiResult<T>(int StatusCode, T? Body, TimeSpan? RetryAfter, string? Error)
{
    [JsonIgnore]
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}
