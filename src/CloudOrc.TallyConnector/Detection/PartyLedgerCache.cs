using System.Collections.Concurrent;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Logging;

namespace CloudOrc.TallyConnector.Detection;

/// <summary>
/// In-memory party ledger → raw mobile text, per company. Refreshed from Tally when the company's master
/// alter-id changed (a ledger was created / edited) or a voucher references an unknown party (at most every
/// 10 minutes, so a "Cash" party that is not a debtor does not cause a ledger export every poll).
/// </summary>
public sealed class PartyLedgerCache(ITallyGateway tally, TimeProvider time, ILogger<PartyLedgerCache> logger)
{
    private static readonly TimeSpan UnknownPartyRefreshInterval = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, Entry> _companies = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Entry(Dictionary<string, string?> Mobiles, long? AltMstId, DateTimeOffset LoadedAt);

    public string? MobileRaw(string companyGuid, string partyName) =>
        _companies.TryGetValue(companyGuid, out var e) && e.Mobiles.TryGetValue(partyName, out var m) ? m : null;

    public async Task EnsureFreshAsync(TallyCompany company, IEnumerable<string> partyNames, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        _companies.TryGetValue(company.Guid, out var entry);
        var stale = entry is null || (company.AltMstId is not null && company.AltMstId != entry.AltMstId);
        if (!stale && entry is not null && now - entry.LoadedAt > UnknownPartyRefreshInterval)
        {
            stale = partyNames.Any(p => !entry.Mobiles.ContainsKey(p));
        }

        if (!stale)
        {
            return;
        }

        try
        {
            var ledgers = await tally.GetPartyLedgersAsync(company.Name, cancellationToken).ConfigureAwait(false);
            Replace(company, ledgers);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TallyResponseException && !cancellationToken.IsCancellationRequested)
        {
            // Events still go out (partyMobile from the old cache or null); the next poll retries.
            logger.LogWarning("Could not refresh party ledgers of {Company}: {Error}", company.Name, ex.Message);
        }
    }

    public void Replace(TallyCompany company, IReadOnlyList<TallyLedger> ledgers)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in ledgers)
        {
            map[l.Name] = l.MobileRaw;
        }

        _companies[company.Guid] = new Entry(map, company.AltMstId, time.GetUtcNow());
    }
}
