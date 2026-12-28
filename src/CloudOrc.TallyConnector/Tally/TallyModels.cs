namespace CloudOrc.TallyConnector.Tally;

public sealed record TallyCompany(string Guid, string Name, long? AltVchId, long? AltMstId);

public sealed record TallyVoucher
{
    public required string Guid { get; init; }
    public long AlterId { get; init; }
    public string? VoucherNumber { get; init; }
    public DateOnly? Date { get; init; }
    public string? VoucherTypeName { get; init; }
    /// <summary>Parent voucher type (computed in the TDL request) - "Sales" for a user type "Sales GST".</summary>
    public string? ParentTypeName { get; init; }
    public string? PartyLedgerName { get; init; }
    /// <summary>Absolute sum of the party ledger entries (falls back to the voucher AMOUNT).</summary>
    public decimal? Amount { get; init; }
    public DateOnly? DueDate { get; init; }
    public bool IsCancelled { get; init; }
    public bool IsOptional { get; init; }
    /// <summary>Stock lines (invoice mode). Quantity / rate are Tally's text ("2 Nos", "50,000.00/Nos"); may be empty.</summary>
    public IReadOnlyList<VoucherItem> Items { get; init; } = [];
    /// <summary>Other ledger lines besides the party (taxes, freight, round off; the sales ledger in accounting mode).</summary>
    public IReadOnlyList<VoucherCharge> Charges { get; init; } = [];
}

public sealed record VoucherItem(string Name, string? Hsn, string? Quantity, string? Rate, decimal? Amount);

public sealed record VoucherCharge(string Ledger, decimal Amount);

public sealed record TallyLedger(string Name, string? Parent, string? MobileRaw);

/// <summary>AikyDoc business record source: one voucher, light (no item lines).</summary>
public sealed record DocVoucher(
    string Guid,
    long AlterId,
    string? VoucherNumber,
    DateOnly? Date,
    string? ParentTypeName,
    string? VoucherTypeName,
    string? PartyLedgerName,
    string? PartyGstin,
    decimal? Amount,
    bool IsCancelled,
    bool IsOptional);

/// <summary>A voucher looked up just before printing. IsInvoiceView: entered as an invoice (items / invoice screen).</summary>
public sealed record PrintableVoucher(string Guid, long MasterId, string? VoucherNumber, bool IsInvoiceView, bool IsCancelled);
