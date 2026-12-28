using System.Globalization;
using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.State;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Logging;

namespace CloudOrc.TallyConnector.Detection;

/// <summary>
/// AikyDoc (document data in AikySpace): when the heartbeat says <see cref="ServerConfig.DocRecords"/>, the sales and
/// purchase invoices, credit and debit notes of each watched company are posted to /api/v1/wa-connector/doc-records,
/// so a scanned bill can be matched to its Tally voucher (number + GSTIN + amount + date). Read only: one light
/// voucher collection per poll, only when Tally's voucher alter-id moved past this service's own cursor.
/// First run: this and the previous financial year. Cancelled and optional vouchers are not sent.
/// </summary>
public sealed class DocRecordsService(
    ITallyGateway tally,
    ICloudOrcApi api,
    ConnectorStore store,
    ConnectorRuntime runtime,
    TimeProvider time,
    ILogger<DocRecordsService> logger)
{
    public const int MaxPerRequest = 200; // ~50 KB JSON, well under the API body limit (100 KB)
    public const int MaxPerPoll = 5_000;

    /// <summary>Parent voucher type → AikyDoc record type (null = not a business record).</summary>
    public static string? RecordTypeOf(DocVoucher v) => (v.ParentTypeName ?? v.VoucherTypeName)?.Trim() switch
    {
        "Sales" => "sales_invoice",
        "Purchase" => "purchase_invoice",
        "Credit Note" => "credit_note",
        "Debit Note" => "debit_note",
        _ => null,
    };

    public static DocRecordDto? ToRecord(DocVoucher v)
    {
        var type = RecordTypeOf(v);
        if (type is null)
        {
            return null;
        }

        return new DocRecordDto(
            v.Guid,
            v.AlterId,
            type,
            string.IsNullOrWhiteSpace(v.VoucherNumber) ? null : v.VoucherNumber.Trim(),
            v.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            v.Amount,
            string.IsNullOrWhiteSpace(v.PartyLedgerName) ? null : v.PartyLedgerName.Trim(),
            v.PartyGstin,
            // sent too, so a voucher cancelled after it was sent stops being matched in AikySpace
            Cancelled: v.IsCancelled || v.IsOptional);
    }

    /// <summary>1 April of the financial year before the one <paramref name="today"/> is in (Indian FY).</summary>
    public static DateOnly BackfillFrom(DateOnly today)
    {
        var fyStartYear = today.Month >= 4 ? today.Year : today.Year - 1;
        return new DateOnly(fyStartYear - 1, 4, 1);
    }

    private static string CursorKey(string companyGuid) => $"doc_records:{companyGuid}";
    private static string BackfillKey(string companyGuid) => $"doc_records_bf:{companyGuid}";
    private static string BackfillAltKey(string companyGuid) => $"doc_records_bf_alt:{companyGuid}";
    private static readonly string Iso = "yyyy-MM-dd";

    /// <returns>Records sent (0 when nothing changed, AikyDoc is off or the send failed).</returns>
    /// <remarks>
    /// First run reads the history one month per poll (a big company never sends one huge answer and Tally stays
    /// responsive), from <see cref="BackfillFrom"/> to next month. Then only vouchers whose alter-id moved past the
    /// cursor (new or changed) are read; the cursor starts at the alter-id seen when the history read began.
    /// </remarks>
    public async Task<int> SyncIfDueAsync(TallyCompany company, ServerConfig? config, CancellationToken cancellationToken)
    {
        if (config?.DocRecords != true || !runtime.IsActivated)
        {
            return 0;
        }

        var today = DateOnly.FromDateTime(time.GetUtcNow().LocalDateTime);
        var end = today.AddDays(31);
        var key = CursorKey(company.Guid);
        var cursor = long.TryParse(store.GetValue(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) ? c : -1;

        // company restored from an older backup: its alter-id went below our cursor → read the history again
        if (cursor > 0 && company.AltVchId is { } alt && alt < cursor)
        {
            logger.LogWarning("Company {Company}: voucher alter-id ({Alt}) is below the AikyDoc cursor - company restored? Reading again.", company.Name, alt);
            cursor = -1;
            store.SetValue(BackfillKey(company.Guid), "");
        }

        if (cursor < 0)
        {
            return await BackfillMonthAsync(company, today, end, cancellationToken).ConfigureAwait(false);
        }

        if (company.AltVchId is { } current && current <= cursor)
        {
            return 0;
        }

        var vouchers = await tally.GetDocVouchersSinceAsync(company.Name, cursor, BackfillFrom(today), end, cancellationToken).ConfigureAwait(false);
        var batch = vouchers.OrderBy(v => v.AlterId).Take(MaxPerPoll).ToList();
        var (ok, sent) = await SendAsync(company, batch, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return sent;
        }

        long done = batch.Count > 0 ? batch[^1].AlterId : cursor;
        if (batch.Count < MaxPerPoll && company.AltVchId is { } top && top > done)
        {
            done = top;
        }

        store.SetValue(key, done.ToString(CultureInfo.InvariantCulture));
        return sent;
    }

    private async Task<int> BackfillMonthAsync(TallyCompany company, DateOnly today, DateOnly end, CancellationToken cancellationToken)
    {
        var bfKey = BackfillKey(company.Guid);
        var altKey = BackfillAltKey(company.Guid);
        var from = DateOnly.TryParseExact(store.GetValue(bfKey), Iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out var f) ? f : (DateOnly?)null;
        if (from is null)
        {
            from = BackfillFrom(today);
            // changes made while the history is read come after this alter-id and are read afterwards
            store.SetValue(altKey, (company.AltVchId ?? 0).ToString(CultureInfo.InvariantCulture));
            logger.LogInformation("AikyDoc: reading the Tally vouchers of {Company} from {From}, one month per poll.", company.Name, from.Value);
        }

        var to = from.Value.AddMonths(1).AddDays(-1);
        var vouchers = await tally.GetDocVouchersSinceAsync(company.Name, 0, from.Value, to, cancellationToken).ConfigureAwait(false);
        var batch = vouchers.Where(v => v.Date is null || (v.Date >= from && v.Date <= to)).OrderBy(v => v.AlterId).ToList();
        var (ok, sent) = await SendAsync(company, batch, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return sent;
        }

        var next = to.AddDays(1);
        if (next > end)
        {
            var startAlt = store.GetValue(altKey) ?? "0";
            store.SetValue(CursorKey(company.Guid), startAlt);
            store.SetValue(bfKey, "");
            logger.LogInformation("AikyDoc: history of {Company} sent; now only new and changed vouchers.", company.Name);
        }
        else
        {
            store.SetValue(bfKey, next.ToString(Iso, CultureInfo.InvariantCulture));
        }

        return sent;
    }

    private async Task<(bool Ok, int Sent)> SendAsync(TallyCompany company, IReadOnlyList<DocVoucher> vouchers, CancellationToken cancellationToken)
    {
        var records = vouchers.Select(ToRecord).OfType<DocRecordDto>().ToList();
        var sent = 0;
        foreach (var chunk in records.Chunk(MaxPerRequest))
        {
            var result = await api.SendDocRecordsAsync(new DocRecordsRequest(company.Guid, company.Name, chunk), cancellationToken).ConfigureAwait(false);
            if (result.StatusCode == 401)
            {
                runtime.MarkAuthInvalid();
                return (false, sent);
            }

            if (!result.IsSuccess)
            {
                // 409: AikyDoc switched off since the heartbeat; 404: an older CloudOrc. Either way: try again later.
                logger.LogWarning("AikyDoc records for {Company} not accepted ({Status} {Error}); trying again next poll.", company.Name, result.StatusCode, result.Error);
                return (false, sent);
            }

            sent += chunk.Length;
        }

        if (sent > 0)
        {
            logger.LogInformation("AikyDoc: sent {Count} Tally voucher(s) of {Company} as business records.", sent, company.Name);
        }

        return (true, sent);
    }
}
