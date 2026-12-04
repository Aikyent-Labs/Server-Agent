namespace CloudOrc.TallyConnector.Domain;

/// <summary>Tally base voucher type → CloudOrc WhatsApp event type (CO-MOD-COM-WA-001 §11).</summary>
public static class EventTypes
{
    public const string SalesInvoiceCreated = "tally.sales_invoice.created.v1";
    public const string ReceiptRecorded = "tally.receipt.recorded.v1";
    public const string SalesOrderCreated = "tally.sales_order.created.v1";
    public const string DeliveryNoteCreated = "tally.delivery_note.created.v1";
    public const string CreditNoteCreated = "tally.credit_note.created.v1";

    private static readonly Dictionary<string, string> ByBaseType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Sales"] = SalesInvoiceCreated,
        ["Receipt"] = ReceiptRecorded,
        ["Sales Order"] = SalesOrderCreated,
        ["Delivery Note"] = DeliveryNoteCreated,
        ["Credit Note"] = CreditNoteCreated,
    };

    public static IReadOnlyCollection<string> All { get; } =
    [
        SalesInvoiceCreated, ReceiptRecorded, SalesOrderCreated, DeliveryNoteCreated, CreditNoteCreated,
    ];

    public static bool IsKnown(string? eventType) => eventType is not null && All.Contains(eventType);

    /// <summary>
    /// The event type for a voucher: the voucher type name itself when it is one of the five built-in
    /// types, else its parent voucher type (user-defined types such as "Sales GST" under "Sales").
    /// </summary>
    public static string? ForVoucher(string? voucherTypeName, string? parentTypeName)
    {
        if (voucherTypeName is not null && ByBaseType.TryGetValue(voucherTypeName.Trim(), out var direct))
        {
            return direct;
        }

        if (parentTypeName is not null && ByBaseType.TryGetValue(parentTypeName.Trim(), out var viaParent))
        {
            return viaParent;
        }

        return null;
    }
}

public static class IdempotencyKey
{
    /// <summary>tally:{connectorId}:{companyGuid}:{voucherGuid}:{eventType}</summary>
    public static string For(string connectorId, string companyGuid, string voucherGuid, string eventType) =>
        $"tally:{connectorId}:{companyGuid}:{voucherGuid}:{eventType}";
}
