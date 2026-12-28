using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Logging;

namespace CloudOrc.TallyConnector.Documents;

/// <summary>Why no Tally print was taken (Printed = got one).</summary>
public enum InvoicePrintOutcome
{
    Printed,
    /// <summary>Printing is paused after Tally did not answer a print (see <see cref="TallyInvoicePrinter.PauseAfterHang"/>).</summary>
    Paused,
    /// <summary>This Tally has no "Printed Invoice" report.</summary>
    NoReport,
    /// <summary>The voucher is gone, cancelled, or its GUID is not a Tally GUID.</summary>
    NotFound,
    /// <summary>Not entered as an invoice (receipt, journal, accounting-mode voucher): Tally prints those differently.</summary>
    NotInvoice,
    /// <summary>Tally answered with something that is not this voucher's print.</summary>
    Unusable,
    /// <summary>Tally could not be reached / answered with an error: try again next poll.</summary>
    TallyError,
}

public sealed record InvoicePrint(InvoicePrintOutcome Outcome, string? Html = null);

public interface ITallyInvoicePrinter
{
    Task<InvoicePrint> PrintAsync(string companyName, string voucherGuid, string? voucherNumber, CancellationToken cancellationToken);
}

/// <summary>
/// Tally's own print of a voucher (the "Printed Invoice" report as HTML), so the customer gets the invoice the way
/// Tally prints it; CloudOrc turns the HTML into the PDF. Tested on TallyPrime 4.1: a print takes 0.2-0.4 s.
///
/// Tally freezes (its export screen stays at 0 % and the XML port stops answering) when a print names a voucher
/// that does not exist or a report it does not have. So, in this order:
/// 1. the report is checked once (and again every 6 hours) with a plain data request that cannot hang;
/// 2. the voucher is looked up by GUID right before printing (a filtered collection: missing = empty answer);
/// 3. only invoice vouchers are printed (receipts etc. have their own Tally format);
/// 4. if a print still gets no answer, printing pauses for <see cref="PauseAfterHang"/> and CloudOrc's own PDF is used.
/// </summary>
public sealed class TallyInvoicePrinter(ITallyTransport transport, TimeProvider time, ILogger<TallyInvoicePrinter> logger) : ITallyInvoicePrinter
{
    public static readonly TimeSpan PauseAfterHang = TimeSpan.FromHours(6);
    public static readonly TimeSpan ReportRecheck = TimeSpan.FromHours(6);
    public const int MaxHtmlChars = 4 * 1024 * 1024;

    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;
    private bool? _hasReport;
    private DateTimeOffset _reportCheckedAt = DateTimeOffset.MinValue;

    public bool IsPaused => time.GetUtcNow() < _pausedUntil;

    public async Task<InvoicePrint> PrintAsync(string companyName, string voucherGuid, string? voucherNumber, CancellationToken cancellationToken)
    {
        if (IsPaused)
        {
            return new InvoicePrint(InvoicePrintOutcome.Paused);
        }

        if (!TallyRequests.IsVoucherGuid(voucherGuid) || string.IsNullOrWhiteSpace(companyName))
        {
            return new InvoicePrint(InvoicePrintOutcome.NotFound);
        }

        try
        {
            if (!await HasReportAsync(companyName, cancellationToken).ConfigureAwait(false))
            {
                return new InvoicePrint(InvoicePrintOutcome.NoReport);
            }

            var voucher = TallyXmlParser.ParsePrintableVoucher(
                await transport.PostAsync(TallyRequests.VoucherByGuid(companyName, voucherGuid), cancellationToken).ConfigureAwait(false), voucherGuid);
            if (voucher is null || voucher.MasterId < 1 || voucher.IsCancelled)
            {
                return new InvoicePrint(InvoicePrintOutcome.NotFound);
            }

            if (!voucher.IsInvoiceView)
            {
                return new InvoicePrint(InvoicePrintOutcome.NotInvoice);
            }

            string html;
            try
            {
                html = await transport.PostAsync(TallyRequests.InvoicePrintHtml(companyName, voucher.MasterId), cancellationToken).ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _pausedUntil = time.GetUtcNow() + PauseAfterHang;
                logger.LogWarning(
                    "Tally did not answer the invoice print of voucher {VoucherNumber} - printing paused for {Hours} hours, CloudOrc makes the PDFs meanwhile. If Tally shows 'Exporting to HTML', press Esc there.",
                    voucher.VoucherNumber ?? voucherNumber, PauseAfterHang.TotalHours);
                return new InvoicePrint(InvoicePrintOutcome.Paused);
            }

            return IsUsablePrint(html, voucher.VoucherNumber ?? voucherNumber)
                ? new InvoicePrint(InvoicePrintOutcome.Printed, html)
                : new InvoicePrint(InvoicePrintOutcome.Unusable);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TallyResponseException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Tally invoice print of {VoucherNumber} not possible now: {Error}", voucherNumber, ex.Message);
            return new InvoicePrint(InvoicePrintOutcome.TallyError);
        }
    }

    private async Task<bool> HasReportAsync(string companyName, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (_hasReport is { } known && now - _reportCheckedAt < ReportRecheck)
        {
            return known;
        }

        var exists = TallyXmlParser.ParseReportExists(
            await transport.PostAsync(TallyRequests.InvoicePrintReportProbe(companyName), cancellationToken).ConfigureAwait(false));
        if (!exists && _hasReport != false)
        {
            logger.LogWarning("This Tally has no '{Report}' report - invoices go with the PDF CloudOrc makes.", TallyRequests.InvoicePrintReport);
        }

        _hasReport = exists;
        _reportCheckedAt = now;
        return exists;
    }

    /// <summary>
    /// Tally's HTML print of this voucher: an HTML document with a table and the voucher number in it (a report
    /// without its voucher prints an empty form, which must never be sent).
    /// </summary>
    internal static bool IsUsablePrint(string? html, string? voucherNumber)
    {
        if (string.IsNullOrWhiteSpace(html) || html.Length > MaxHtmlChars)
        {
            return false;
        }

        var start = html.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (!start.StartsWith("<HTML", StringComparison.OrdinalIgnoreCase) || html.IndexOf("<TABLE", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(voucherNumber))
        {
            return true;
        }

        // As a cell's whole text (">INV/12<"), not just anywhere: "1" is in every Width="1".
        var number = voucherNumber.Trim();
        return new[] { number, System.Net.WebUtility.HtmlEncode(number) }.Distinct().Any(n =>
            System.Text.RegularExpressions.Regex.IsMatch(html, ">\\s*" + System.Text.RegularExpressions.Regex.Escape(n) + "\\s*<",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2)));
    }
}
