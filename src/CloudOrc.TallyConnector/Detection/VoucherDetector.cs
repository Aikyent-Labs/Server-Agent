using System.Globalization;
using CloudOrc.TallyConnector.Domain;
using CloudOrc.TallyConnector.Outbox;
using CloudOrc.TallyConnector.Tally;

namespace CloudOrc.TallyConnector.Detection;

public sealed record DetectionResult(IReadOnlyList<DetectedEvent> Events, IReadOnlyDictionary<string, long> Watermarks);

/// <summary>
/// Pure detection step: vouchers fetched with $AlterID &gt; min(watermarks) → candidate events for enabled
/// event types whose AlterID is above that type's watermark, plus the advanced watermarks. Cancelled /
/// optional vouchers and vouchers without a GUID never produce events. Duplicate suppression for altered
/// vouchers happens at commit time against the persisted emitted-key ledger.
/// </summary>
public static class VoucherDetector
{
    public static DetectionResult Detect(
        string connectorId,
        string companyGuid,
        IReadOnlyList<TallyVoucher> vouchers,
        IReadOnlyDictionary<string, long> watermarks,
        IReadOnlySet<string> enabledEventTypes,
        Func<string, string?> partyMobileRaw,
        string defaultCountryCode,
        DateTimeOffset now)
    {
        var events = new List<DetectedEvent>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var maxFetched = vouchers.Count == 0 ? 0 : vouchers.Max(v => v.AlterId);

        foreach (var v in vouchers.OrderBy(v => v.AlterId))
        {
            var eventType = EventTypes.ForVoucher(v.VoucherTypeName, v.ParentTypeName);
            if (eventType is null || !enabledEventTypes.Contains(eventType) || v.IsCancelled || v.IsOptional)
            {
                continue;
            }

            if (!watermarks.TryGetValue(eventType, out var mark) || v.AlterId <= mark)
            {
                continue;
            }

            var key = IdempotencyKey.For(connectorId, companyGuid, v.Guid, eventType);
            if (!seenKeys.Add(key))
            {
                continue;
            }

            var raw = v.PartyLedgerName is null ? null : partyMobileRaw(v.PartyLedgerName);
            events.Add(new DetectedEvent(
                eventType,
                key,
                companyGuid,
                v.Guid,
                v.AlterId,
                now,
                new EventPayload
                {
                    PartyName = v.PartyLedgerName,
                    PartyMobile = PhoneNormalizer.ToE164(raw, defaultCountryCode),
                    VoucherNumber = v.VoucherNumber,
                    VoucherDate = v.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    Amount = v.Amount,
                    Currency = "INR",
                    DueDate = v.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    Items = v.Items.Count > 0 ? v.Items : null,
                    Charges = v.Charges.Count > 0 ? v.Charges : null,
                }));
        }

        // Every voucher with AlterID in (min watermark, maxFetched] was in the response, so each enabled
        // type's watermark can advance to maxFetched (never backwards).
        var next = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (eventType, mark) in watermarks)
        {
            next[eventType] = enabledEventTypes.Contains(eventType) ? Math.Max(mark, maxFetched) : mark;
        }

        return new DetectionResult(events, next);
    }
}
