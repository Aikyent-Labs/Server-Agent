using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.Outbox;
using CloudOrc.TallyConnector.State;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector.Documents;

/// <summary>
/// Finds an exported invoice PDF for a voucher: *.pdf in the folder whose file name contains the voucher
/// number (also with / \ : replaced by - or _, since those cannot appear in file names), written within
/// 10 minutes before detection or later, ≤5 MB. Newest match wins.
/// </summary>
public static class PdfLocator
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    public static string? Find(string folder, string voucherNumber, DateTimeOffset detectedAt)
    {
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(voucherNumber) || !Directory.Exists(folder))
        {
            return null;
        }

        var variants = new[] { voucherNumber, Replace(voucherNumber, '-'), Replace(voucherNumber, '_'), Replace(voucherNumber, '\0') }
            .Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var earliest = (detectedAt - Window).UtcDateTime;

        try
        {
            return new DirectoryInfo(folder).EnumerateFiles("*.pdf", SearchOption.TopDirectoryOnly)
                .Where(f => variants.Any(v => ContainsToken(Path.GetFileNameWithoutExtension(f.Name), v)))
                .Where(f => (f.CreationTimeUtc >= earliest || f.LastWriteTimeUtc >= earliest) && f.Length is > 0 and <= CloudOrcApiClient.MaxDocumentBytes)
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => f.FullName)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>"INV-1" matches "INV-1.pdf" / "Invoice INV-1 Acme.pdf" but not "INV-10.pdf".</summary>
    internal static bool ContainsToken(string fileName, string token)
    {
        var start = 0;
        while (true)
        {
            var i = fileName.IndexOf(token, start, StringComparison.OrdinalIgnoreCase);
            if (i < 0)
            {
                return false;
            }

            var end = i + token.Length;
            var beforeOk = i == 0 || !SameClass(fileName[i - 1], token[0]);
            var afterOk = end == fileName.Length || !SameClass(fileName[end], token[^1]);
            if (beforeOk && afterOk)
            {
                return true;
            }

            start = i + 1;
        }
    }

    private static bool SameClass(char a, char b) =>
        (char.IsDigit(a) && char.IsDigit(b)) || (char.IsLetter(a) && char.IsLetter(b));

    private static string Replace(string value, char with) =>
        with == '\0'
            ? new string(value.Where(c => c is not ('/' or '\\' or ':')).ToArray())
            : new string(value.Select(c => c is '/' or '\\' or ':' ? with : c).ToArray());
}

/// <summary>
/// The PDF that goes with an event, in this order:
/// 1. a PDF the customer exported into <see cref="TallyConnectorOptions.PdfExportFolder"/> (2 polls to appear);
/// 2. Tally's own invoice print (<see cref="ITallyInvoicePrinter"/>), when CloudOrc asks for it for this event type
///    (heartbeat tallyPrint + documentEvents) - with a folder only at the last poll, without one right after detection;
/// 3. none: the event is released and CloudOrc makes the PDF from the voucher data.
/// An event is never held back for long: a definite "no" from Tally releases it at once, a Tally that cannot be
/// reached is tried once more on the next poll.
/// </summary>
public sealed class PdfAttachmentService(
    ConnectorStore store,
    ICloudOrcApi api,
    ConnectorRuntime runtime,
    ITallyInvoicePrinter printer,
    IOptions<TallyConnectorOptions> options,
    ILogger<PdfAttachmentService> logger)
{
    public const int MaxPolls = 2;

    /// <param name="companies">Loaded Tally companies (names for printing); empty = Tally not reachable now.</param>
    /// <param name="config">The server configuration (null = not known yet: no printing).</param>
    /// <param name="justDetected">false = the pass before detection: every waiting event, a miss is counted and after
    /// <see cref="MaxPolls"/> it goes without. true = the pass right after detection: only events not tried yet, only Tally prints, no miss counted.</param>
    public async Task ProcessAsync(IReadOnlyList<TallyCompany> companies, ServerConfig? config, bool justDetected, CancellationToken cancellationToken)
    {
        var folder = options.Value.PdfExportFolder;
        var hasFolder = !string.IsNullOrWhiteSpace(folder);
        if (justDetected && hasFolder)
        {
            return; // the folder gets its two polls first
        }

        foreach (var row in store.AwaitingPdf())
        {
            if (justDetected && row.PdfPolls > 0)
            {
                continue;
            }

            if (!justDetected && hasFolder)
            {
                var path = PdfLocator.Find(folder!, row.VoucherNumber ?? "", row.CreatedAt);
                if (path is not null && runtime.IsActivated)
                {
                    var result = await api.UploadDocumentAsync(path, cancellationToken).ConfigureAwait(false);
                    if (Attached(row, result, $"PDF {Path.GetFileName(path)}"))
                    {
                        continue;
                    }
                }
            }

            var lastPoll = row.PdfPolls + 1 >= MaxPolls;
            var printWanted = config?.PrintsFor(row.EventType) == true && runtime.IsActivated;
            if (printWanted && (!hasFolder || lastPoll))
            {
                var company = companies.FirstOrDefault(c => string.Equals(c.Guid, row.CompanyGuid, StringComparison.OrdinalIgnoreCase));
                if (company is not null)
                {
                    var outcome = await TryTallyPrintAsync(row, company, cancellationToken).ConfigureAwait(false);
                    if (outcome == PrintStep.Attached)
                    {
                        continue;
                    }

                    if (outcome == PrintStep.GiveUp)
                    {
                        Release(row, "Tally print not available");
                        continue;
                    }
                }
            }
            else if (!printWanted && !hasFolder)
            {
                Release(row, "no PDF source");
                continue;
            }

            if (!justDetected && store.RecordPdfMiss(row.Seq, MaxPolls))
            {
                logger.LogInformation("No PDF for voucher {VoucherNumber} after {Polls} polls - sending without a document.", row.VoucherNumber, MaxPolls);
            }
        }
    }

    private enum PrintStep
    {
        Attached,
        /// <summary>Tally gave a definite no (or CloudOrc could not read the print): send without, now.</summary>
        GiveUp,
        /// <summary>Tally / CloudOrc not reachable now: count a miss, try again next poll.</summary>
        TryLater,
    }

    private async Task<PrintStep> TryTallyPrintAsync(OutboxRow row, TallyCompany company, CancellationToken cancellationToken)
    {
        var print = await printer.PrintAsync(company.Name, row.VoucherGuid, row.VoucherNumber, cancellationToken).ConfigureAwait(false);
        if (print.Outcome == InvoicePrintOutcome.TallyError)
        {
            return PrintStep.TryLater;
        }

        if (print.Outcome != InvoicePrintOutcome.Printed || print.Html is null)
        {
            logger.LogDebug("No Tally print for voucher {VoucherNumber}: {Outcome}.", row.VoucherNumber, print.Outcome);
            return PrintStep.GiveUp;
        }

        var result = await api.UploadPrintAsync(print.Html, PrintFileName(row.VoucherNumber), cancellationToken).ConfigureAwait(false);
        if (Attached(row, result, "Tally's invoice print"))
        {
            return PrintStep.Attached;
        }

        // 4xx: CloudOrc will not take this print (older CloudOrc, unreadable) - trying again gives the same answer.
        return result.StatusCode is >= 400 and < 500 and not 401 and not 408 and not 429 ? PrintStep.GiveUp : PrintStep.TryLater;
    }

    private bool Attached(OutboxRow row, ApiResult<DocumentResponse> result, string what)
    {
        if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.Body?.DocumentRef))
        {
            store.AttachDocument(row.Seq, result.Body!.DocumentRef!);
            logger.LogInformation("Attached {What} to voucher {VoucherNumber}.", what, row.VoucherNumber);
            return true;
        }

        if (result.StatusCode == 401)
        {
            runtime.MarkAuthInvalid();
        }

        logger.LogWarning("Upload of {What} for voucher {VoucherNumber} failed ({Error}).", what, row.VoucherNumber, result.Error ?? "no documentRef");
        return false;
    }

    private void Release(OutboxRow row, string why)
    {
        if (store.RecordPdfMiss(row.Seq, 1))
        {
            logger.LogInformation("Voucher {VoucherNumber} goes without an attached PDF ({Why}); CloudOrc makes it.", row.VoucherNumber, why);
        }
    }

    /// <summary>"Invoice INV-12.html": the voucher number with characters a file name cannot hold replaced.</summary>
    internal static string PrintFileName(string? voucherNumber)
    {
        var clean = new string((voucherNumber ?? "").Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ' ' ? c : '-').ToArray()).Trim('.', ' ');
        if (clean.Length > 60)
        {
            clean = clean[..60];
        }

        return clean.Length == 0 ? "Invoice.html" : $"Invoice {clean}.html";
    }
}
