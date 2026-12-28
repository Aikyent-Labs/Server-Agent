using System.Text;
using CloudOrc.TallyConnector.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector.Tally;

/// <summary>Raw transport: POST one XML envelope to Tally's HTTP server and return the decoded body.</summary>
public interface ITallyTransport
{
    Task<string> PostAsync(string xml, CancellationToken cancellationToken);
}

public sealed class TallyHttpTransport : ITallyTransport, IDisposable
{
    private const int MaxResponseBytes = 64 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly TallyEndpoint _endpoint;

    public TallyHttpTransport(IOptions<TallyConnectorOptions> options, TallyEndpoint endpoint)
    {
        var o = options.Value;
        _endpoint = endpoint;
        _http = new HttpClient(new SocketsHttpHandler { UseProxy = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(o.TallyTimeoutSeconds, 5, 300)),
            MaxResponseContentBufferSize = MaxResponseBytes,
        };
    }

    public async Task<string> PostAsync(string xml, CancellationToken cancellationToken)
    {
        using var content = new StringContent(xml, Encoding.UTF8, "text/xml");
        using var response = await _http.PostAsync(_endpoint.Uri, content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return Decode(bytes);
    }

    /// <summary>Tally answers in UTF-8 or UTF-16 LE (with or without BOM) depending on release / settings.</summary>
    internal static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        // UTF-16 LE without BOM: "<\0" pattern.
        if (bytes.Length >= 4 && bytes[1] == 0 && bytes[3] == 0 && bytes[0] != 0)
        {
            return Encoding.Unicode.GetString(bytes);
        }

        return Encoding.UTF8.GetString(bytes);
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Typed Tally reads used by the connector.</summary>
public interface ITallyGateway
{
    Task<IReadOnlyList<TallyCompany>> GetCompaniesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<TallyVoucher>> GetVouchersSinceAsync(string companyName, long afterAlterId, DateOnly from, DateOnly to, CancellationToken cancellationToken);
    Task<IReadOnlyList<TallyLedger>> GetPartyLedgersAsync(string companyName, CancellationToken cancellationToken);

    /// <summary>AikyDoc business records (light voucher read). Default: none (test doubles, older gateways).</summary>
    Task<IReadOnlyList<DocVoucher>> GetDocVouchersSinceAsync(string companyName, long afterAlterId, DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<DocVoucher>>([]);
}

public sealed class TallyGateway(ITallyTransport transport, ILogger<TallyGateway> logger) : ITallyGateway
{
    private bool _partyFilterUnsupported;

    public async Task<IReadOnlyList<TallyCompany>> GetCompaniesAsync(CancellationToken cancellationToken) =>
        TallyXmlParser.ParseCompanies(await transport.PostAsync(TallyRequests.CompanyList(), cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<TallyVoucher>> GetVouchersSinceAsync(string companyName, long afterAlterId, DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
        TallyXmlParser.ParseVouchers(await transport.PostAsync(TallyRequests.VouchersSince(companyName, afterAlterId, from, to), cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<DocVoucher>> GetDocVouchersSinceAsync(string companyName, long afterAlterId, DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
        TallyXmlParser.ParseDocVouchers(await transport.PostAsync(TallyRequests.DocVouchersSince(companyName, afterAlterId, from, to), cancellationToken).ConfigureAwait(false));

    public async Task<IReadOnlyList<TallyLedger>> GetPartyLedgersAsync(string companyName, CancellationToken cancellationToken)
    {
        if (!_partyFilterUnsupported)
        {
            try
            {
                return TallyXmlParser.ParseLedgers(await transport.PostAsync(TallyRequests.PartyLedgers(companyName, true), cancellationToken).ConfigureAwait(false));
            }
            catch (TallyResponseException ex)
            {
                // Only give up on the filter when the unfiltered request works (a "company not loaded"
                // error fails both and must not disable the filter for good).
                var all = TallyXmlParser.ParseLedgers(await transport.PostAsync(TallyRequests.PartyLedgers(companyName, false), cancellationToken).ConfigureAwait(false));
                _partyFilterUnsupported = true;
                logger.LogWarning("Tally rejected the Sundry Debtors/Creditors ledger filter ({Error}); using all ledgers from now on.", ex.Message);
                return all;
            }
        }

        return TallyXmlParser.ParseLedgers(await transport.PostAsync(TallyRequests.PartyLedgers(companyName, false), cancellationToken).ConfigureAwait(false));
    }
}
