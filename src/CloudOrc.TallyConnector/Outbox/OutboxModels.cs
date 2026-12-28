using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudOrc.TallyConnector.Outbox;

/// <summary>The only voucher data that leaves the machine (CO-MOD-COM-WA-001 §11).</summary>
public sealed record EventPayload
{
    public string? PartyName { get; init; }

    /// <summary>E.164 or null (missing / invalid mobile - always sent so the server can report it).</summary>
    public string? PartyMobile { get; init; }

    public string? VoucherNumber { get; init; }

    /// <summary>yyyy-MM-dd</summary>
    public string? VoucherDate { get; init; }

    public decimal? Amount { get; init; }

    public string Currency { get; init; } = "INR";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DueDate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DocumentRef { get; init; }

    /// <summary>Invoice lines so CloudOrc can make the invoice PDF when no exported PDF is attached.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Tally.VoucherItem>? Items { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Tally.VoucherCharge>? Charges { get; init; }
}

public sealed record DetectedEvent(
    string EventType,
    string IdempotencyKey,
    string CompanyGuid,
    string VoucherGuid,
    long AlterId,
    DateTimeOffset OccurredAt,
    EventPayload Payload);

public static class OutboxStates
{
    public const string AwaitingPdf = "awaiting_pdf";
    public const string Ready = "ready";
    public const string Sent = "sent";
    public const string Rejected = "rejected";
}

public sealed record OutboxRow(
    long Seq,
    string IdempotencyKey,
    string EventType,
    string CompanyGuid,
    string VoucherGuid,
    long AlterId,
    DateTimeOffset OccurredAt,
    string? VoucherNumber,
    string PayloadJson,
    string? DocumentRef,
    string State,
    int PdfPolls,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    string? ServerStatus,
    DateTimeOffset CreatedAt);

public static class ConnectorJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        // Machine-to-machine JSON (never embedded in HTML): keep "+91..." and "&" literal instead of +.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
