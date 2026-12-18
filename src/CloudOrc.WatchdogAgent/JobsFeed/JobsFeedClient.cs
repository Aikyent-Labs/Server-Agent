using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CloudOrc.Agent.Contracts.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.WatchdogAgent.JobsFeed;

/// <summary>Outcome of one backend call. Never holds the credential.</summary>
public sealed record FeedResponse(int? StatusCode, string? Body, string? Error)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;

    /// <summary>409 on the engine events endpoint = "already have this event" = delivered.</summary>
    public bool IsDuplicate => StatusCode == 409;

    public bool IsNotFound => StatusCode == 404;

    /// <summary>The call could not be made at all (not enrolled / no address).</summary>
    public bool NotConfigured { get; init; }

    public string Describe() => Error ?? $"HTTP {StatusCode}";

    public static FeedResponse Unconfigured { get; } = new(null, null, "not enrolled / no backend address") { NotConfigured = true };
}

public interface IJobsFeedTransport
{
    /// <summary>The agent id of the enrolled Control Agent (null when not enrolled).</summary>
    string? AgentId { get; }

    Task<FeedResponse> GetAsync(string route, CancellationToken cancellationToken);

    Task<FeedResponse> PostJsonAsync(string route, string json, CancellationToken cancellationToken);
}

/// <summary>
/// HTTPS to the control plane as the Control Agent: Bearer = its current session credential, client certificate =
/// its mTLS certificate (LocalMachine\My) when one was issued - the same two things
/// CloudOrc.ControlAgent.Transport.BackendApiClient sends, so requireAgent / requireAgentForEngineEvents accept it.
/// </summary>
public sealed class JobsFeedClient : IJobsFeedTransport, IDisposable
{
    private readonly IAgentLinkSource _links;
    private readonly HttpClient _http;
    private readonly ILogger<JobsFeedClient> _logger;

    public JobsFeedClient(IAgentLinkSource links, IOptions<JobsFeedOptions> options, ILogger<JobsFeedClient> logger)
    {
        _links = links;
        _logger = logger;
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        };
        handler.SslOptions.LocalCertificateSelectionCallback = (_, _, _, _, _) => ClientCertificate()!;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(Math.Max(5, options.Value.HttpTimeoutSeconds)) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CloudOrcWatchdog", AgentVersionInfo.GetVersion()));
    }

    public string? AgentId => _links.Current()?.AgentId;

    public Task<FeedResponse> GetAsync(string route, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, route, null, cancellationToken);

    public Task<FeedResponse> PostJsonAsync(string route, string json, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, route, json, cancellationToken);

    private async Task<FeedResponse> SendAsync(HttpMethod method, string route, string? json, CancellationToken cancellationToken)
    {
        var link = _links.Current();
        if (link is null)
        {
            return FeedResponse.Unconfigured;
        }

        using var request = new HttpRequestMessage(method, new Uri(link.BaseAddress, route.TrimStart('/')));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", link.Credential);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new FeedResponse((int)response.StatusCode, body.Length > 256 * 1024 ? body[..(256 * 1024)] : body, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new FeedResponse(null, null, "timed out");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Jobs feed request to {Route} failed.", route);
            return new FeedResponse(null, null, $"network error: {ex.Message}");
        }
        catch (IOException ex)
        {
            return new FeedResponse(null, null, $"I/O error: {ex.Message}");
        }
    }

    private X509Certificate2? ClientCertificate()
    {
        var thumbprint = _links.Current()?.ClientCertificateThumbprint;
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return null;
        }

        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            var matches = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            var cert = matches.Count > 0 ? matches[0] : null;
            return cert is { HasPrivateKey: true } && cert.NotAfter > DateTime.Now ? cert : null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();
}
