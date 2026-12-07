using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using CloudOrc.Agent.Contracts.Tally;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>
/// The only code in the agent that talks to Tally. One long-lived HttpClient (connection reuse, no process
/// start per call - the old path launched powershell.exe for every request), strict local-only settings
/// (no proxy, no redirects, no cookies, no credentials), and two levels of admission control:
/// <list type="bullet">
/// <item>per port: <see cref="TallyGatewayOptions.MaxConcurrentPerPort"/> (Tally answers one request at a time, so a
/// second request only queues inside Tally and makes both look slow);</item>
/// <item>per server: <see cref="TallyGatewayOptions.MaxConcurrentTotal"/> (a shared RDS host with many Tally users
/// is never flooded).</item>
/// </list>
/// On top of that a CPU-aware governor (<see cref="ITallyLoadSignal"/>): when the whole machine is above
/// <see cref="TallyGatewayOptions.CpuSoftLimitPercent"/> only half the total slots are used, above
/// <see cref="TallyGatewayOptions.CpuHardLimitPercent"/> only one - the people working in Tally on this server always win
/// over background sync. Waiting is bounded by the command's own timeout and reported as TALLY_BUSY (nothing sent).
/// The response is streamed and capped, so a huge Tally answer can never exhaust memory. All failures become a
/// typed <see cref="TallyHttpPostResult"/>; nothing throws to the caller.
/// </summary>
public sealed class TallyHttpGateway : IDisposable
{
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly TallyGatewayOptions _options;
    private readonly ILogger<TallyHttpGateway> _logger;
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _perPort = new();
    private readonly SemaphoreSlim _total;
    private readonly int _perPortLimit;
    private readonly int _totalLimit;
    private readonly ITallyLoadSignal? _load;
    private int _active;

    public TallyHttpGateway(IOptions<TallyGatewayOptions> options, ILogger<TallyHttpGateway> logger, HttpMessageHandler? handler = null, ITallyLoadSignal? load = null)
    {
        _options = options.Value;
        _logger = logger;
        _load = load;
        _totalLimit = Math.Clamp(_options.MaxConcurrentTotal, 1, 64);
        _perPortLimit = Math.Clamp(_options.MaxConcurrentPerPort, 1, 2);
        _total = new SemaphoreSlim(_totalLimit);
        _ownsClient = true;
        _client = new HttpClient(handler ?? CreateHandler(_options), disposeHandler: true)
        {
            // Per-call timeouts are enforced with a CancellationToken (timeoutSec of each command).
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static SocketsHttpHandler CreateHandler(TallyGatewayOptions options) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        Credentials = null,
        AutomaticDecompression = System.Net.DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(options.ConnectTimeoutSeconds, 1, 60)),
        // Reuse the TCP connection between calls, but not forever (Tally restarts, port changes).
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 2,
        MaxResponseHeadersLength = 64
    };

    /// <summary>Calls in flight right now (for telemetry / tests).</summary>
    public int InFlight => Volatile.Read(ref _active);

    /// <summary>Machine CPU is above the soft limit (background work such as the inventory scan should yield).</summary>
    public bool UnderPressure => _options.CpuSoftLimitPercent > 0 && _load?.CpuPercent is { } cpu && cpu >= _options.CpuSoftLimitPercent;

    /// <summary>Total slots usable right now, given machine CPU (governor).</summary>
    public int EffectiveTotalLimit()
    {
        if (_options.CpuSoftLimitPercent <= 0 || _load?.CpuPercent is not { } cpu)
        {
            return _totalLimit;
        }

        if (cpu >= _options.CpuHardLimitPercent)
        {
            return 1;
        }

        return cpu >= _options.CpuSoftLimitPercent ? Math.Max(1, _totalLimit / 2) : _totalLimit;
    }

    /// <param name="waitForSlot">false = background caller: if Tally / the server is busy right now, return TALLY_BUSY at
    /// once instead of queueing in front of user-driven requests.</param>
    public async Task<TallyHttpPostResult> PostAsync(ValidatedTallyRequest request, CancellationToken cancellationToken, bool waitForSlot = true)
    {
        var watch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSec));

        var portGate = _perPort.GetOrAdd(request.Port, _ => new SemaphoreSlim(_perPortLimit, _perPortLimit));
        var heldBudget = false;
        var heldTotal = false;
        var heldPort = false;
        try
        {
            // Waiting for a slot counts against the command's own timeout; nothing has been sent yet, so a
            // timeout here is safe to retry (reported as TALLY_BUSY, not as an uncertain TALLY_TIMEOUT).
            try
            {
                if (waitForSlot)
                {
                    await ReserveBudgetAsync(timeout.Token).ConfigureAwait(false);
                    heldBudget = true;
                    await _total.WaitAsync(timeout.Token).ConfigureAwait(false);
                    heldTotal = true;
                    await portGate.WaitAsync(timeout.Token).ConfigureAwait(false);
                    heldPort = true;
                }
                else
                {
                    heldBudget = TryReserveBudget();
                    heldTotal = heldBudget && _total.Wait(0);
                    heldPort = heldTotal && portGate.Wait(0);
                    if (!heldPort)
                    {
                        return TallyHttpPostResult.Fail(TallyErrorCodes.Busy, $"Tally port {request.Port} is busy; the request was not sent.", watch.ElapsedMilliseconds);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return TallyHttpPostResult.Fail(TallyErrorCodes.Busy, $"Tally port {request.Port} is busy; the request was not sent.", watch.ElapsedMilliseconds);
            }

            return await SendAsync(request, watch, timeout.Token, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (heldPort)
            {
                portGate.Release();
            }

            if (heldTotal)
            {
                _total.Release();
            }

            if (heldBudget)
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }

    /// <summary>
    /// Governor: take one of the CPU-dependent slots atomically (check + increment in one CompareExchange, so two
    /// callers can never both see "one free" and both start). Released in PostAsync's finally.
    /// </summary>
    private bool TryReserveBudget()
    {
        while (true)
        {
            var current = Volatile.Read(ref _active);
            if (current >= EffectiveTotalLimit())
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _active, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>While the machine is hot, wait until a slot of the reduced limit is free (bounded by the token).</summary>
    private async Task ReserveBudgetAsync(CancellationToken token)
    {
        while (!TryReserveBudget())
        {
            await Task.Delay(50, token).ConfigureAwait(false);
        }
    }

    private async Task<TallyHttpPostResult> SendAsync(ValidatedTallyRequest request, Stopwatch watch, CancellationToken timeoutToken, CancellationToken outerToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{request.Port}/")
        {
            Version = new Version(1, 1),
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        var content = new ByteArrayContent(request.Body);
        // Exact content-type text (Tally is picky; "text/xml;charset=utf-8" without a space, as the old path sent).
        content.Headers.TryAddWithoutValidation("Content-Type", request.ContentType);
        message.Content = content;
        foreach (var (name, value) in request.Headers)
        {
            message.Headers.TryAddWithoutValidation(name, value);
        }

        try
        {
            using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeoutToken).ConfigureAwait(false);
            var (body, truncated) = await ReadCappedAsync(response.Content, request.MaxResponseBytes, timeoutToken).ConfigureAwait(false);
            watch.Stop();
            return new TallyHttpPostResult
            {
                Ok = true,
                HttpStatus = (int)response.StatusCode,
                LatencyMs = watch.ElapsedMilliseconds,
                Truncated = truncated,
                BodyBase64 = Convert.ToBase64String(body),
                BodySha256 = Convert.ToHexStringLower(SHA256.HashData(body))
            };
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested && !timeoutToken.IsCancellationRequested)
        {
            // Neither our per-call timer nor the caller cancelled: this is SocketsHttpHandler.ConnectTimeout. The TCP
            // connection never opened (a closed port on Windows retries the SYN instead of refusing at once), so
            // nothing reached Tally: UNREACHABLE (safe to retry), never the uncertain TALLY_TIMEOUT.
            _logger.LogDebug("Tally on port {Port} did not accept a connection within the connect timeout.", request.Port);
            return TallyHttpPostResult.Fail(TallyErrorCodes.TallyUnreachable,
                $"ConnectTimeout 127.0.0.1:{request.Port} ({Math.Clamp(_options.ConnectTimeoutSeconds, 1, 60)}s)", watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            return TallyHttpPostResult.Fail(TallyErrorCodes.TallyTimeout, $"Tally did not answer within {request.TimeoutSec}s on port {request.Port}.", watch.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            var reason = ex.InnerException is SocketException se
                ? $"{se.SocketErrorCode} 127.0.0.1:{request.Port}"
                : $"{ex.HttpRequestError} 127.0.0.1:{request.Port}";
            _logger.LogDebug("Tally on port {Port} is not reachable: {Reason}", request.Port, reason);
            return TallyHttpPostResult.Fail(TallyErrorCodes.TallyUnreachable, reason, watch.ElapsedMilliseconds);
        }
        catch (IOException ex)
        {
            // Connection dropped mid-response (Tally closed / crashed while answering).
            return TallyHttpPostResult.Fail(TallyErrorCodes.TallyUnreachable, $"Connection to Tally port {request.Port} was lost: {ex.GetType().Name}", watch.ElapsedMilliseconds);
        }
    }

    /// <summary>Reads at most <paramref name="max"/> bytes; more → truncated (and the rest is not read).</summary>
    public static async Task<(byte[] Body, bool Truncated)> ReadCappedAsync(HttpContent content, int max, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var capacity = content.Headers.ContentLength is { } len && len > 0 ? (int)Math.Min(len, max) : Math.Min(max, 64 * 1024);
        using var buffer = new MemoryStream(capacity);
        var chunk = new byte[81920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return (buffer.ToArray(), false);
            }

            var room = max - (int)buffer.Length;
            if (read > room)
            {
                buffer.Write(chunk, 0, room);
                return (buffer.ToArray(), true);
            }

            buffer.Write(chunk, 0, read);
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _client.Dispose();
        }

        _total.Dispose();
        foreach (var gate in _perPort.Values)
        {
            gate.Dispose();
        }
    }
}
