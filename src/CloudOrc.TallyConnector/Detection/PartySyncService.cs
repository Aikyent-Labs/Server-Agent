using System.Globalization;
using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.Domain;
using CloudOrc.TallyConnector.State;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector.Detection;

/// <summary>
/// Data-quality sync: once per day per company (and on first run) the party ledgers (name + mobile) are
/// posted to /api/v1/wa-connector/parties in chunks of ≤5,000. Mobile = E.164 when valid, otherwise the raw
/// Tally text (so the server can list invalid numbers), null when empty.
/// </summary>
public sealed class PartySyncService(
    ITallyGateway tally,
    ICloudOrcApi api,
    ConnectorStore store,
    PartyLedgerCache cache,
    ConnectorRuntime runtime,
    IOptions<TallyConnectorOptions> options,
    TimeProvider time,
    ILogger<PartySyncService> logger)
{
    public const int MaxPartiesPerRequest = 5_000;
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public static IReadOnlyList<PartyDto> ToParties(IEnumerable<TallyLedger> ledgers, string defaultCountryCode) =>
        ledgers.Select(l =>
        {
            var raw = string.IsNullOrWhiteSpace(l.MobileRaw) ? null : l.MobileRaw.Trim();
            return new PartyDto(l.Name, raw is null ? null : PhoneNormalizer.ToE164(raw, defaultCountryCode) ?? raw);
        }).ToList();

    public async Task SyncIfDueAsync(TallyCompany company, CancellationToken cancellationToken)
    {
        var key = $"party_sync:{company.Guid}";
        var now = time.GetUtcNow();
        var mstKey = $"party_sync_mst:{company.Guid}";
        var last = store.GetValue(key);
        // A ledger was created / altered in Tally since the last sync (master alter-id moved): sync now, not tomorrow.
        var mstUnchanged = company.AltMstId is not { } mst || store.GetValue(mstKey) == mst.ToString(CultureInfo.InvariantCulture);
        if (mstUnchanged && last is not null && DateTimeOffset.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var lastAt) && now - lastAt < Interval)
        {
            return;
        }

        var ledgers = await tally.GetPartyLedgersAsync(company.Name, cancellationToken).ConfigureAwait(false);
        cache.Replace(company, ledgers);
        var parties = ToParties(ledgers, options.Value.DefaultCountryCode);

        foreach (var chunk in parties.Chunk(MaxPartiesPerRequest))
        {
            var result = await api.SendPartiesAsync(new PartiesRequest(company.Guid, chunk), cancellationToken).ConfigureAwait(false);
            if (result.StatusCode == 401)
            {
                runtime.MarkAuthInvalid();
                return;
            }

            if (!result.IsSuccess)
            {
                logger.LogWarning("Party sync for {Company} failed ({Error}); retrying next poll.", company.Name, result.Error);
                return;
            }
        }

        store.SetValue(key, ConnectorStateDatabase.Timestamp(now));
        if (company.AltMstId is { } doneMst)
        {
            store.SetValue(mstKey, doneMst.ToString(CultureInfo.InvariantCulture));
        }
        logger.LogInformation("Party sync for {Company}: {Count} ledger(s), {WithMobile} with a valid mobile.",
            company.Name, parties.Count, parties.Count(p => p.Mobile?.StartsWith('+') == true));
    }
}
