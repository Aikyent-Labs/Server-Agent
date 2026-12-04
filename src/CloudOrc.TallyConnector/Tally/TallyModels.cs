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
}

public sealed record TallyLedger(string Name, string? Parent, string? MobileRaw);
