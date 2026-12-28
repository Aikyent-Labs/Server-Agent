using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.Outbox;
using CloudOrc.TallyConnector.State;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector.Api;

public interface ICloudOrcApi
{
    Task<ApiResult<RegisterResponse>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken);
    Task<ApiResult<HeartbeatResponse>> HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken);
    Task<ApiResult<EventsResponse>> SendEventsAsync(EventsRequest request, CancellationToken cancellationToken);
    Task<ApiResult<object>> SendPartiesAsync(PartiesRequest request, CancellationToken cancellationToken);
    Task<ApiResult<DocumentResponse>> UploadDocumentAsync(string filePath, CancellationToken cancellationToken);

    /// <summary>Tally's own print of a voucher (HTML); CloudOrc turns it into the PDF. 422 = it could not.</summary>
    Task<ApiResult<DocumentResponse>> UploadPrintAsync(string html, string fileName, CancellationToken cancellationToken);

    /// <summary>AikyDoc business records. 409 = AikyDoc is not on (stop until the heartbeat says so). Default: 404 (older doubles).</summary>
    Task<ApiResult<object>> SendDocRecordsAsync(DocRecordsRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new ApiResult<object>(404, null, null, "not supported"));
}

/// <summary>
/// HTTP client for /api/v1/wa-connector/*. Authorization: Bearer &lt;credential&gt; on every call except
/// register. Never throws for HTTP / network failures - the outcome (status, Retry-After) is returned
/// so callers can apply <see cref="Outbox.BackoffPolicy"/>. Request / response bodies are never logged.
/// </summary>
public sealed class CloudOrcApiClient : ICloudOrcApi, IDisposable
{
    public const long MaxDocumentBytes = 5 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly ICredentialSource _credentials;

    public CloudOrcApiClient(IOptions<TallyConnectorOptions> options, ICredentialSource credentials)
        : this(new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) }), options.Value.ValidatedApiBase(), credentials)
    {
    }

    public CloudOrcApiClient(HttpClient http, Uri baseAddress, ICredentialSource credentials)
    {
        _http = http;
        _http.BaseAddress = baseAddress;
        _http.Timeout = TimeSpan.FromSeconds(60);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"CloudOrc-TallyConnector/{ConnectorVersion.Current}");
        _credentials = credentials;
    }

    public Task<ApiResult<RegisterResponse>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken) =>
        SendAsync<RegisterResponse>(HttpMethod.Post, "api/v1/wa-connector/register", JsonContent.Create(request, options: ConnectorJson.Options), authenticated: false, cancellationToken);

    public Task<ApiResult<HeartbeatResponse>> HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken) =>
        SendAsync<HeartbeatResponse>(HttpMethod.Post, "api/v1/wa-connector/heartbeat", JsonContent.Create(request, options: ConnectorJson.Options), authenticated: true, cancellationToken);

    public Task<ApiResult<EventsResponse>> SendEventsAsync(EventsRequest request, CancellationToken cancellationToken) =>
        SendAsync<EventsResponse>(HttpMethod.Post, "api/v1/wa-connector/events", JsonContent.Create(request, options: ConnectorJson.Options), authenticated: true, cancellationToken);

    public Task<ApiResult<object>> SendPartiesAsync(PartiesRequest request, CancellationToken cancellationToken) =>
        SendAsync<object>(HttpMethod.Post, "api/v1/wa-connector/parties", JsonContent.Create(request, options: ConnectorJson.Options), authenticated: true, cancellationToken);

    public Task<ApiResult<object>> SendDocRecordsAsync(DocRecordsRequest request, CancellationToken cancellationToken) =>
        SendAsync<object>(HttpMethod.Post, "api/v1/wa-connector/doc-records", JsonContent.Create(request, options: ConnectorJson.Options), authenticated: true, cancellationToken);

    public async Task<ApiResult<DocumentResponse>> UploadDocumentAsync(string filePath, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length > MaxDocumentBytes)
            {
                return new ApiResult<DocumentResponse>(413, null, null, "document missing or larger than 5 MB");
            }

            bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ApiResult<DocumentResponse>(0, null, null, $"could not read document: {ex.GetType().Name}");
        }

        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", Path.GetFileName(filePath));
        return await SendAsync<DocumentResponse>(HttpMethod.Post, "api/v1/wa-connector/documents", form, authenticated: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ApiResult<DocumentResponse>> UploadPrintAsync(string html, string fileName, CancellationToken cancellationToken)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(html);
        if (bytes.Length > MaxDocumentBytes)
        {
            return new ApiResult<DocumentResponse>(413, null, null, "print larger than 5 MB");
        }

        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/html") { CharSet = "utf-8" };
        form.Add(file, "file", fileName);
        return await SendAsync<DocumentResponse>(HttpMethod.Post, "api/v1/wa-connector/documents", form, authenticated: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ApiResult<T>> SendAsync<T>(HttpMethod method, string path, HttpContent content, bool authenticated, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (authenticated)
        {
            var credential = _credentials.Credential;
            if (string.IsNullOrEmpty(credential))
            {
                return new ApiResult<T>(401, default, null, "no connector credential");
            }

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        }

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var retryAfter = RetryAfterOf(response);
            if (!response.IsSuccessStatusCode)
            {
                return new ApiResult<T>(status, default, retryAfter, $"HTTP {status}");
            }

            T? body = default;
            if (response.Content.Headers.ContentLength is not 0)
            {
                try
                {
                    body = await response.Content.ReadFromJsonAsync<T>(ConnectorJson.Options, cancellationToken).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    // Empty / non-JSON success body: treat as success without details.
                }
            }

            return new ApiResult<T>(status, body, retryAfter, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !cancellationToken.IsCancellationRequested)
        {
            return new ApiResult<T>(0, default, null, ex is TaskCanceledException ? "timeout" : $"network error: {ex.Message}");
        }
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        var ra = response.Headers.RetryAfter;
        if (ra is null)
        {
            return null;
        }

        if (ra.Delta is { } delta)
        {
            return delta;
        }

        if (ra.Date is { } date)
        {
            var d = date - DateTimeOffset.UtcNow;
            return d > TimeSpan.Zero ? d : TimeSpan.Zero;
        }

        return null;
    }

    public void Dispose() => _http.Dispose();
}

public static class ConnectorVersion
{
    public static string Current { get; } =
        typeof(ConnectorVersion).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
        ?? typeof(ConnectorVersion).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";
}
