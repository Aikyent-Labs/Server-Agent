using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.Outbox;
using CloudOrc.TallyConnector.State;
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
/// Each poll: for every event awaiting a PDF, upload the matching file (→ documentRef) or count a miss; after
/// <see cref="MaxPolls"/> misses (or failed uploads) the event is released without a document.
/// </summary>
public sealed class PdfAttachmentService(
    ConnectorStore store,
    ICloudOrcApi api,
    ConnectorRuntime runtime,
    IOptions<TallyConnectorOptions> options,
    ILogger<PdfAttachmentService> logger)
{
    public const int MaxPolls = 2;

    public async Task ProcessAsync(CancellationToken cancellationToken)
    {
        var folder = options.Value.PdfExportFolder;
        foreach (var row in store.AwaitingPdf())
        {
            var path = string.IsNullOrWhiteSpace(folder) ? null : PdfLocator.Find(folder!, row.VoucherNumber ?? "", row.CreatedAt);
            if (path is not null && runtime.IsActivated)
            {
                var result = await api.UploadDocumentAsync(path, cancellationToken).ConfigureAwait(false);
                if (result.IsSuccess && !string.IsNullOrWhiteSpace(result.Body?.DocumentRef))
                {
                    store.AttachDocument(row.Seq, result.Body!.DocumentRef!);
                    logger.LogInformation("Attached PDF {File} to voucher {VoucherNumber}.", Path.GetFileName(path), row.VoucherNumber);
                    continue;
                }

                if (result.StatusCode == 401)
                {
                    runtime.MarkAuthInvalid();
                }

                logger.LogWarning("PDF upload for voucher {VoucherNumber} failed ({Error}).", row.VoucherNumber, result.Error ?? "no documentRef");
            }

            if (store.RecordPdfMiss(row.Seq, MaxPolls))
            {
                logger.LogInformation("No PDF for voucher {VoucherNumber} after {Polls} polls - sending without a document.", row.VoucherNumber, MaxPolls);
            }
        }
    }
}
