using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.State;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector.Detection;

/// <summary>
/// One company, one poll: baseline new event types, fetch vouchers above the lowest watermark, map them to
/// events and commit events + watermarks in one transaction. Also owns the party-ledger mobile cache
/// (refreshed when the company's master alter-id changes or an unknown party appears).
/// </summary>
public sealed class DetectionService(
    ITallyGateway tally,
    ConnectorStore store,
    PartyLedgerCache partyCache,
    IOptions<TallyConnectorOptions> options,
    TimeProvider time,
    ILogger<DetectionService> logger)
{
    public Task<int> ProcessCompanyAsync(string connectorId, TallyCompany company, IReadOnlySet<string> enabledEventTypes, CancellationToken cancellationToken) =>
        ProcessCompanyAsync(connectorId, company, enabledEventTypes, null, cancellationToken);

    /// <param name="printEventTypes">Event types whose new events wait for Tally's own invoice print (see PdfAttachmentService).</param>
    public async Task<int> ProcessCompanyAsync(string connectorId, TallyCompany company, IReadOnlySet<string> enabledEventTypes, IReadOnlySet<string>? printEventTypes, CancellationToken cancellationToken)
    {
        var o = options.Value;
        var now = time.GetUtcNow();
        store.RemoveWatermarksExcept(company.Guid, enabledEventTypes);
        if (enabledEventTypes.Count == 0)
        {
            return 0;
        }

        var stored = store.GetWatermarks(company.Guid);
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var from = today.AddDays(-Math.Clamp(o.LookbackDays, 1, 366));
        var to = today.AddDays(31);

        // Company restored from an older backup: its alter-id high-water mark went below our watermark.
        if (company.AltVchId is { } altVch && stored.Count > 0 && altVch < stored.Values.Min())
        {
            logger.LogWarning("Company {Company}: Tally voucher alter-id ({Alt}) is below the stored watermark - company restored? Re-baselining.", company.Name, altVch);
            stored = stored.ToDictionary(kv => kv.Key, _ => altVch);
            store.SetWatermarks(company.Guid, stored, now);
        }

        // First sighting of an event type: baseline (existing vouchers are not sent) unless backfill is on.
        var missing = enabledEventTypes.Where(t => !stored.ContainsKey(t)).ToList();
        if (missing.Count > 0)
        {
            long baseline = 0;
            if (!o.BackfillOnFirstRun)
            {
                baseline = company.AltVchId
                    ?? (await tally.GetVouchersSinceAsync(company.Name, 0, from, to, cancellationToken).ConfigureAwait(false))
                        .Select(v => v.AlterId).DefaultIfEmpty(0).Max();
            }

            var merged = stored.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            foreach (var t in missing)
            {
                merged[t] = baseline;
            }

            store.SetWatermarks(company.Guid, merged, now);
            stored = merged;
            logger.LogInformation("Company {Company}: watching {Types} from alter-id {Baseline}.", company.Name, string.Join(", ", missing), baseline);
        }

        var watermarks = stored.Where(kv => enabledEventTypes.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var after = watermarks.Values.Min();
        if (company.AltVchId is { } current && current <= after)
        {
            return 0; // nothing changed in this company since the last poll
        }

        var vouchers = await tally.GetVouchersSinceAsync(company.Name, after, from, to, cancellationToken).ConfigureAwait(false);
        if (vouchers.Count == 0)
        {
            return 0;
        }

        var parties = vouchers.Select(v => v.PartyLedgerName).OfType<string>();
        await partyCache.EnsureFreshAsync(company, parties, cancellationToken).ConfigureAwait(false);

        var result = VoucherDetector.Detect(
            connectorId, company.Guid, vouchers, watermarks, enabledEventTypes,
            name => partyCache.MobileRaw(company.Guid, name), o.DefaultCountryCode, now);

        // A PDF is awaited when the customer exports PDFs into a folder, or when Tally's own print goes with this event.
        var folder = !string.IsNullOrWhiteSpace(o.PdfExportFolder);
        var enqueued = store.CommitDetection(company.Guid, result.Events, result.Watermarks,
            e => folder || (printEventTypes?.Contains(e.EventType) ?? false), now);
        foreach (var e in enqueued)
        {
            logger.LogInformation("Detected {EventType} {VoucherNumber} for {Party} (mobile {Mobile}).",
                e.EventType, e.Payload.VoucherNumber, e.Payload.PartyName, Domain.PhoneMask.Mask(e.Payload.PartyMobile));
        }

        return enqueued.Count;
    }
}
