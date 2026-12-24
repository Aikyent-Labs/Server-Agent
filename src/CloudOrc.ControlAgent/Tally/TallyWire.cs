using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CloudOrc.Agent.Contracts.Tally;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>What one HTTP POST to Tally sends: exact bytes, exact headers, response cap.</summary>
public sealed record TallyWireRequest(
    int Port,
    byte[] Body,
    string ContentType,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    int MaxResponseBytes);

/// <summary>Raw bytes Tally answered (never decoded) and whether the cap cut them.</summary>
public sealed record TallyWireResponse(int Status, byte[] Body, bool Truncated);

/// <summary>A failed wire call: which phase, and why (code is decided by the gateway from the phase).</summary>
public sealed class TallyWireException(string phase, string message, string? detail = null, Exception? inner = null)
    : Exception(message, inner)
{
    public string Phase { get; } = phase;

    public string? Detail { get; } = detail;
}

/// <summary>
/// Live state of one wire call, written by the transport and read by the gateway (timings for the result and log)
/// and by the stuck-call watchdog (<see cref="Abort"/> closes the socket from outside).
/// </summary>
public sealed class TallyCallProgress
{
    private readonly Lock _gate = new();
    private Action? _abort;
    private bool _aborted;

    public string Phase { get; set; } = TallyErrorPhases.Connect;

    public long? ConnectMs { get; set; }

    public long? SendMs { get; set; }

    public long? FirstByteMs { get; set; }

    public long? ReadMs { get; set; }

    public long BytesSent { get; set; }

    public long BytesReceived { get; set; }

    public bool Aborted
    {
        get
        {
            lock (_gate)
            {
                return _aborted;
            }
        }
    }

    /// <summary>Registers how to kill the call (the transport passes "dispose the socket").</summary>
    public void OnAbort(Action abort)
    {
        bool runNow;
        lock (_gate)
        {
            _abort = abort;
            runNow = _aborted;
        }

        if (runNow)
        {
            abort();
        }
    }

    /// <summary>Forces the call to end now (socket closed). Safe to call more than once and before the socket exists.</summary>
    public void Abort()
    {
        Action? abort;
        lock (_gate)
        {
            if (_aborted)
            {
                return;
            }

            _aborted = true;
            abort = _abort;
        }

        try
        {
            abort?.Invoke();
        }
        catch (Exception)
        {
            // best effort: the socket may already be gone
        }
    }
}

/// <summary>One HTTP POST to Tally. The real one is <see cref="TallySocketTransport"/>; tests inject fakes.</summary>
public interface ITallyTransport
{
    /// <param name="connectTimeout">TCP connect budget (expiry of it → phase connect).</param>
    /// <param name="cancellationToken">The whole call's deadline (timeoutSec, capped by expiresAt) + agent stop.</param>
    Task<TallyWireResponse> SendAsync(TallyWireRequest request, TallyCallProgress progress, TimeSpan connectTimeout, CancellationToken cancellationToken);
}

/// <summary>
/// Minimal HTTP/1.1 client on a raw socket, written for Tally's XML/JSON port. Deliberately NOT HttpClient:
/// <list type="bullet">
/// <item>one new TCP connection per call and "Connection: close" (no pooled keep-alive socket Tally may have
/// dropped);</item>
/// <item>the body is sent with an explicit Content-Length, never chunked, never "Expect: 100-continue", no BOM
/// added; no proxy, no redirects, no cookies, no credentials; host is always 127.0.0.1 (IPv4 loopback);</item>
/// <item>every phase (connect / send / first byte / read) is timed separately, so a failure says where the time
/// went;</item>
/// <item>the answer is read by Content-Length when present, chunked when declared, otherwise until Tally closes,
/// and cut at maxResponseBytes (truncated);</item>
/// <item>bytes are returned exactly as received (Tally may answer UTF-16 LE with a BOM; the API decodes).</item>
/// </list>
/// </summary>
public sealed class TallySocketTransport : ITallyTransport
{
    private const int MaxHeaderBytes = 64 * 1024;

    public async Task<TallyWireResponse> SendAsync(TallyWireRequest request, TallyCallProgress progress, TimeSpan connectTimeout, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        progress.OnAbort(socket.Dispose);
        var watch = Stopwatch.StartNew();
        try
        {
            // ---- connect
            progress.Phase = TallyErrorPhases.Connect;
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connectCts.CancelAfter(connectTimeout);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, request.Port), connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !progress.Aborted)
                {
                    // A closed local port on Windows is often not refused at once (the SYN is retried): our own connect
                    // timer fired. Nothing reached Tally.
                    throw new TallyWireException(TallyErrorPhases.Connect,
                        $"Could not connect to Tally on 127.0.0.1:{request.Port} within {connectTimeout.TotalSeconds:0}s (is TallyPrime running with its XML port on {request.Port}?).");
                }
                catch (SocketException ex) when (!progress.Aborted)
                {
                    throw new TallyWireException(TallyErrorPhases.Connect,
                        $"Could not connect to Tally on 127.0.0.1:{request.Port} ({ex.SocketErrorCode}). Is TallyPrime running with its XML port on {request.Port}?", inner: ex);
                }
            }

            progress.ConnectMs = watch.ElapsedMilliseconds;

            // ---- send (head + body in one buffer: one write, exact Content-Length)
            progress.Phase = TallyErrorPhases.Send;
            var started = watch.ElapsedMilliseconds;
            var payload = BuildRequest(request);
            var sent = 0;
            while (sent < payload.Length)
            {
                var n = await socket.SendAsync(payload.AsMemory(sent), SocketFlags.None, cancellationToken).ConfigureAwait(false);
                if (n <= 0)
                {
                    throw new TallyWireException(TallyErrorPhases.Send, "Tally closed the connection while the request was being sent.", TallyErrorDetails.ConnectionClosed);
                }

                sent += n;
                progress.BytesSent = sent;
            }

            progress.SendMs = watch.ElapsedMilliseconds - started;

            // ---- first byte, then read
            progress.Phase = TallyErrorPhases.FirstByte;
            started = watch.ElapsedMilliseconds;
            var reader = new Reader(socket, progress, cancellationToken);
            var response = await ReadResponseAsync(reader, request.MaxResponseBytes, progress, watch, started).ConfigureAwait(false);
            return response;
        }
        catch (TallyWireException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw; // the gateway knows which deadline fired
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
        {
            if (progress.Aborted || cancellationToken.IsCancellationRequested)
            {
                // The socket was closed under us by the watchdog / deadline / agent stop.
                throw new OperationCanceledException("Tally call aborted.", ex, cancellationToken);
            }

            throw new TallyWireException(progress.Phase,
                $"Tally closed the connection on 127.0.0.1:{request.Port} during {progress.Phase} ({Describe(ex)}).", TallyErrorDetails.ConnectionClosed, ex);
        }
        finally
        {
            try
            {
                socket.Dispose();
            }
            catch (Exception)
            {
                // ignore
            }
        }
    }

    private static string Describe(Exception ex) => ex is SocketException se ? se.SocketErrorCode.ToString() : ex.GetType().Name;

    /// <summary>Request line + headers + body. Header values were validated against the allowlist (no CR/LF possible).</summary>
    public static byte[] BuildRequest(TallyWireRequest request)
    {
        var head = new StringBuilder(256)
            .Append("POST / HTTP/1.1\r\n")
            .Append("Host: 127.0.0.1:").Append(request.Port.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
            .Append("Content-Type: ").Append(request.ContentType).Append("\r\n");
        foreach (var (name, value) in request.Headers)
        {
            head.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        head.Append("Content-Length: ").Append(request.Body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
            .Append("Connection: close\r\n\r\n");
        var headBytes = Encoding.ASCII.GetBytes(head.ToString());
        var all = new byte[headBytes.Length + request.Body.Length];
        headBytes.CopyTo(all, 0);
        request.Body.CopyTo(all, headBytes.Length);
        return all;
    }

    private static async Task<TallyWireResponse> ReadResponseAsync(Reader reader, int max, TallyCallProgress progress, Stopwatch watch, long firstByteStarted)
    {
        while (true)
        {
            var head = await reader.ReadHeadAsync(() =>
            {
                if (progress.FirstByteMs is null)
                {
                    progress.FirstByteMs = watch.ElapsedMilliseconds - firstByteStarted;
                    progress.Phase = TallyErrorPhases.Read;
                }
            }).ConfigureAwait(false);
            var readStarted = watch.ElapsedMilliseconds;
            var (status, contentLength, chunked) = ParseHead(head);
            if (status is >= 100 and < 200)
            {
                continue; // 100 Continue / 1xx: never asked for, skipped if a server sends one anyway
            }

            byte[] body;
            bool truncated;
            if (chunked)
            {
                (body, truncated) = await reader.ReadChunkedAsync(max).ConfigureAwait(false);
            }
            else if (contentLength is { } length)
            {
                (body, truncated) = await reader.ReadLengthAsync(length, max).ConfigureAwait(false);
            }
            else
            {
                (body, truncated) = await reader.ReadToCloseAsync(max).ConfigureAwait(false);
            }

            progress.ReadMs = watch.ElapsedMilliseconds - readStarted;
            return new TallyWireResponse(status, body, truncated);
        }
    }

    public static (int Status, long? ContentLength, bool Chunked) ParseHead(string head)
    {
        var lines = head.Split("\r\n");
        var statusLine = lines[0];
        // "HTTP/1.1 200 OK"
        if (!statusLine.StartsWith("HTTP/1.", StringComparison.OrdinalIgnoreCase) || statusLine.Length < 12
            || !int.TryParse(statusLine.AsSpan(9, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var status))
        {
            throw new TallyWireException(TallyErrorPhases.Read, "Tally answered something that is not HTTP/1.x.", TallyErrorDetails.BadResponse);
        }

        long? length = null;
        var chunked = false;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = line.AsSpan(0, colon).Trim();
            var value = line.AsSpan(colon + 1).Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var l) && l >= 0)
            {
                length = l;
            }
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                     && value.ToString().Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                chunked = true;
            }
        }

        return (status, chunked ? null : length, chunked);
    }

    /// <summary>Buffered socket reader with a byte counter.</summary>
    private sealed class Reader(Socket socket, TallyCallProgress progress, CancellationToken token)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _start;
        private int _end;
        private bool _eof;

        private async ValueTask<bool> FillAsync(Action? onFirstByte = null)
        {
            if (_eof)
            {
                return false;
            }

            if (_start == _end)
            {
                _start = _end = 0;
            }
            else if (_end == _buffer.Length)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }

            var n = await socket.ReceiveAsync(_buffer.AsMemory(_end), SocketFlags.None, token).ConfigureAwait(false);
            if (n <= 0)
            {
                _eof = true;
                return false;
            }

            onFirstByte?.Invoke();
            _end += n;
            progress.BytesReceived += n;
            return true;
        }

        public async Task<string> ReadHeadAsync(Action onFirstByte)
        {
            var head = new MemoryStream();
            while (true)
            {
                // Look for CRLFCRLF in head + buffered bytes.
                for (var i = _start; i < _end; i++)
                {
                    head.WriteByte(_buffer[i]);
                    if (head.Length >= 4)
                    {
                        var h = head.GetBuffer();
                        var len = (int)head.Length;
                        if (h[len - 4] == '\r' && h[len - 3] == '\n' && h[len - 2] == '\r' && h[len - 1] == '\n')
                        {
                            _start = i + 1;
                            return Encoding.ASCII.GetString(h, 0, len - 4);
                        }
                    }

                    if (head.Length > MaxHeaderBytes)
                    {
                        throw new TallyWireException(TallyErrorPhases.Read, "Tally's response headers are larger than 64 KB.", TallyErrorDetails.BadResponse);
                    }
                }

                _start = _end;
                if (!await FillAsync(onFirstByte).ConfigureAwait(false))
                {
                    throw new TallyWireException(progress.Phase,
                        head.Length == 0
                            ? "Tally closed the connection without answering."
                            : "Tally closed the connection in the middle of the response headers.",
                        TallyErrorDetails.ConnectionClosed);
                }
            }
        }

        public async Task<(byte[], bool)> ReadLengthAsync(long length, int max)
        {
            var want = (int)Math.Min(length, max);
            var body = new MemoryStream(Math.Min(want, 1024 * 1024));
            while (body.Length < want)
            {
                if (_start == _end && !await FillAsync().ConfigureAwait(false))
                {
                    throw new TallyWireException(TallyErrorPhases.Read,
                        $"Tally closed the connection after {body.Length} of {length} body bytes.", TallyErrorDetails.ConnectionClosed);
                }

                var take = (int)Math.Min(_end - _start, want - body.Length);
                body.Write(_buffer, _start, take);
                _start += take;
            }

            return (body.ToArray(), length > max);
        }

        public async Task<(byte[], bool)> ReadToCloseAsync(int max)
        {
            var body = new MemoryStream(64 * 1024);
            while (true)
            {
                if (_start == _end && !await FillAsync().ConfigureAwait(false))
                {
                    return (body.ToArray(), false);
                }

                var room = max - (int)body.Length;
                var available = _end - _start;
                if (available > room)
                {
                    body.Write(_buffer, _start, room);
                    _start += room;
                    return (body.ToArray(), true);
                }

                body.Write(_buffer, _start, available);
                _start = _end;
            }
        }

        public async Task<(byte[], bool)> ReadChunkedAsync(int max)
        {
            var body = new MemoryStream(64 * 1024);
            while (true)
            {
                var sizeLine = await ReadLineAsync().ConfigureAwait(false);
                var semi = sizeLine.IndexOf(';');
                var hex = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
                if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var size) || size < 0)
                {
                    throw new TallyWireException(TallyErrorPhases.Read, "Tally sent an invalid chunk size.", TallyErrorDetails.BadResponse);
                }

                if (size == 0)
                {
                    return (body.ToArray(), false); // trailers are ignored (Connection: close)
                }

                var room = max - body.Length;
                var (chunk, _) = await ReadLengthAsync(size, (int)Math.Min(size, Math.Max(0, room))).ConfigureAwait(false);
                body.Write(chunk);
                if (size > room)
                {
                    return (body.ToArray(), true);
                }

                await ReadLineAsync().ConfigureAwait(false); // CRLF after the chunk
            }
        }

        private async Task<string> ReadLineAsync()
        {
            var line = new StringBuilder();
            while (true)
            {
                if (_start == _end && !await FillAsync().ConfigureAwait(false))
                {
                    throw new TallyWireException(TallyErrorPhases.Read, "Tally closed the connection in the middle of a chunked body.", TallyErrorDetails.ConnectionClosed);
                }

                var b = _buffer[_start++];
                if (b == '\n')
                {
                    return line.ToString().TrimEnd('\r');
                }

                if (line.Length > 1024)
                {
                    throw new TallyWireException(TallyErrorPhases.Read, "Tally sent an invalid chunked body.", TallyErrorDetails.BadResponse);
                }

                line.Append((char)b);
            }
        }
    }
}
