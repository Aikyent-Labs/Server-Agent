using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.FileTransfer;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.FileTransfer;

/// <summary>
/// file.fetch: downloads a staged upload onto this server fast and safely.
/// <list type="bullet">
/// <item>Parallel: the file is split into ranges fetched at once, each over its own HTTP/1.1 connection (HTTP/2
///   would multiplex them onto ONE connection and a per-connection limit would cap the whole file again).</item>
/// <item>Resumable: finished ranges are recorded next to the partial file (&lt;dest&gt;.cevpart.json). A repeated
///   command for the same file (network drop, agent restart, new attempt) downloads only the missing ranges.</item>
/// <item>Safe: written to &lt;dest&gt;.cevpart, SHA-256 checked, then moved onto the final name in one step, so a
///   half-written file never appears under its real name. Destination and URL host are checked first.</item>
/// <item>Fair: at most <see cref="FileFetchOptions.MaxConcurrentTransfers"/> transfers run at once on a server;
///   others wait for a slot.</item>
/// </list>
/// The command result carries a <see cref="FileFetchResult"/> in <c>data</c>.
/// </summary>
public sealed partial class FileFetchHandler : ITypedCommandHandler, IDisposable
{
    internal const string PartSuffix = ".cevpart";
    internal const string StateSuffix = ".cevpart.json";
    private const long MinChunk = 256 * 1024;
    private const long MaxChunk = 64L * 1024 * 1024;

    private readonly FileFetchOptions _options;
    private readonly string? _backendUrl;
    private readonly ILogger<FileFetchHandler> _logger;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _slots;

    public FileFetchHandler(
        IOptions<FileFetchOptions> options,
        IOptions<BackendConnectionOptions> backend,
        ILogger<FileFetchHandler> logger,
        HttpMessageHandler? httpHandler = null)
    {
        _options = options.Value;
        _backendUrl = backend.Value.Url;
        _logger = logger;
        _slots = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentTransfers));
        _http = new HttpClient(httpHandler ?? new SocketsHttpHandler
        {
            MaxConnectionsPerServer = Math.Max(4, _options.MaxParallel * Math.Max(1, _options.MaxConcurrentTransfers)),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AutomaticDecompression = DecompressionMethods.None,
            // A signed URL never redirects; following one could leave the allowed host.
            AllowAutoRedirect = false
        }, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public string CommandType => FileTransferCommandTypes.Fetch;

    public async Task<TypedCommandAcceptance> HandleAsync(TypedCommandContext context, CancellationToken cancellationToken)
    {
        var p = context.Parameters<FileFetchParameters>();
        if (Validate(p, _options.MaxFileBytes) is { } invalid)
        {
            return TypedCommandDispatcher.Rejected(FileTransferReasonCodes.Invalid, invalid);
        }

        if (CheckDestination(p!.DestinationPath!) is { } badPath)
        {
            return TypedCommandDispatcher.Rejected(FileTransferReasonCodes.PathNotAllowed, badPath);
        }

        var url = new Uri(p.Url!);
        if (!IsHostAllowed(url, _backendUrl, _options.AllowedHosts, _options.AllowLoopbackHttp))
        {
            return TypedCommandDispatcher.Rejected(FileTransferReasonCodes.HostNotAllowed, $"Files are only fetched from the CloudOrc API (not {url.Host}).");
        }

        if (!await _slots.WaitAsync(TimeSpan.FromSeconds(Math.Max(1, _options.QueueWaitSeconds)), cancellationToken).ConfigureAwait(false))
        {
            return TypedCommandDispatcher.Rejected(FileTransferReasonCodes.Busy, "Too many transfers are running on this server. Try again shortly.");
        }

        try
        {
            return await TransferAsync(p, url, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }

    // ------------------------------------------------------------------ validation

    public static string? Validate(FileFetchParameters? p, long maxFileBytes)
    {
        if (p is null) return "Parameters are missing.";
        if (string.IsNullOrWhiteSpace(p.TransferId) || !TransferIdPattern().IsMatch(p.TransferId)) return "transferId is invalid.";
        if (!Uri.TryCreate(p.Url, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)) return "url must be an absolute https URL.";
        if (string.IsNullOrWhiteSpace(p.DestinationPath)) return "destinationPath is required.";
        if (p.SizeBytes < 0 || p.SizeBytes > maxFileBytes) return $"sizeBytes must be between 0 and {maxFileBytes}.";
        if (string.IsNullOrWhiteSpace(p.Sha256) || !Sha256Pattern().IsMatch(p.Sha256)) return "sha256 must be 64 hex characters.";
        if (p.Parallel is { } n && (n < 1 || n > 16)) return "parallel must be 1-16.";
        if (p.ChunkBytes is { } c && (c < MinChunk || c > MaxChunk)) return $"chunkBytes must be {MinChunk}-{MaxChunk}.";
        return null;
    }

    /// <summary>
    /// The final file must be a plain absolute path on a local drive (no UNC, no "..", no device paths) and not
    /// inside Windows / Program Files / ProgramData, so a command can never overwrite system or agent files.
    /// </summary>
    public static string? CheckDestination(string path)
    {
        var raw = path;
        if (raw != raw.Trim()) return "destinationPath must not start or end with a space.";
        if (raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal)) return "Network paths are not allowed.";
        if (!DrivePathPattern().IsMatch(raw)) return "destinationPath must be an absolute path such as E:\\Folder\\file.ext.";
        if (raw.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0 || raw.IndexOf(':', 2) >= 0) return "destinationPath contains characters that are not allowed.";
        var segments = raw[3..].Split(['\\', '/'], StringSplitOptions.None);
        if (segments.Any(s => s is "." or ".." || s.Length == 0)) return "destinationPath must not contain empty, '.' or '..' parts.";
        var name = segments[^1];
        if (name.EndsWith(PartSuffix, StringComparison.OrdinalIgnoreCase) || name.EndsWith(StateSuffix, StringComparison.OrdinalIgnoreCase)) return "destinationPath has a reserved extension.";
        if (name.TrimEnd().EndsWith('.') || name != name.Trim()) return "The file name must not end with a dot or a space.";

        var normalized = raw.Replace('/', '\\');
        foreach (var blocked in BlockedRoots())
        {
            if (normalized.Equals(blocked, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(blocked + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return "System folders cannot be written.";
            }
        }

        return null;
    }

    private static IEnumerable<string> BlockedRoots()
    {
        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData
                 })
        {
            var p = Environment.GetFolderPath(folder);
            if (!string.IsNullOrEmpty(p)) yield return p.TrimEnd('\\');
        }

        yield return @"C:\Windows";
        yield return @"C:\Program Files";
        yield return @"C:\Program Files (x86)";
        yield return @"C:\ProgramData";
    }

    /// <summary>The backend's own host, any host under its parent domain (api-uat.x.com and api.x.com), configured extras.</summary>
    public static bool IsHostAllowed(Uri url, string? backendUrl, IEnumerable<string>? extraHosts, bool allowLoopbackHttp)
    {
        var host = url.IdnHost.ToLowerInvariant();
        if (url.IsLoopback) return allowLoopbackHttp;
        if (url.Scheme != Uri.UriSchemeHttps) return false;
        if (extraHosts?.Any(h => string.Equals(h?.Trim(), host, StringComparison.OrdinalIgnoreCase)) == true) return true;
        if (!Uri.TryCreate(backendUrl, UriKind.Absolute, out var backend)) return false;
        var backendHost = backend.IdnHost.ToLowerInvariant();
        if (host == backendHost) return true;
        var parent = ParentDomain(backendHost);
        return parent is not null && (host == parent || host.EndsWith("." + parent, StringComparison.Ordinal));
    }

    private static string? ParentDomain(string host)
    {
        if (IPAddress.TryParse(host, out _)) return null;
        var labels = host.Split('.');
        return labels.Length >= 2 ? string.Join('.', labels[^2..]) : null;
    }

    // ------------------------------------------------------------------ transfer

    private async Task<TypedCommandAcceptance> TransferAsync(FileFetchParameters p, Uri url, CancellationToken ct)
    {
        var destination = p.DestinationPath!.Trim().Replace('/', '\\');
        var part = destination + PartSuffix;
        var stateFile = destination + StateSuffix;
        var size = p.SizeBytes;
        var sha = p.Sha256!.ToLowerInvariant();
        var parallel = Math.Clamp(p.Parallel ?? _options.DefaultParallel, 1, Math.Max(1, _options.MaxParallel));
        var chunk = Math.Clamp(p.ChunkBytes ?? _options.DefaultChunkBytes, MinChunk, MaxChunk);
        var clock = Stopwatch.StartNew();

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TypedCommandDispatcher.Rejected(FileTransferReasonCodes.WriteFailed, $"The folder could not be created: {ex.Message}");
        }

        long resumedBytes = 0;
        var ranged = false;
        try
        {
            if (size == 0)
            {
                await File.WriteAllBytesAsync(part, [], ct).ConfigureAwait(false);
            }
            else
            {
                ranged = await SupportsRangesAsync(url, size, ct).ConfigureAwait(false);
                if (ranged)
                {
                    resumedBytes = await DownloadRangesAsync(url, part, stateFile, size, sha, chunk, parallel, ct).ConfigureAwait(false);
                }
                else
                {
                    DeleteQuietly(stateFile);
                    await DownloadWholeAsync(url, part, size, ct).ConfigureAwait(false);
                }
            }
        }
        catch (FetchException ex)
        {
            _logger.LogWarning("file.fetch {TransferId} failed: {Reason}", p.TransferId, ex.Message);
            return TypedCommandDispatcher.Rejected(ex.ReasonCode, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "file.fetch {TransferId}: writing {Part} failed.", p.TransferId, part);
            return TypedCommandDispatcher.Rejected(FileTransferReasonCodes.WriteFailed, $"The file could not be written on the server: {ex.Message}");
        }

        var actualSize = new FileInfo(part).Length;
        if (actualSize != size)
        {
            DeleteQuietly(part);
            DeleteQuietly(stateFile);
            return TypedCommandDispatcher.Rejected(FileTransferReasonCodes.SizeMismatch, $"Expected {size} bytes, got {actualSize}.");
        }

        var actualSha = await HashFileAsync(part, ct).ConfigureAwait(false);
        if (!string.Equals(actualSha, sha, StringComparison.Ordinal))
        {
            // Never keep (or resume) a file that does not match: the next attempt starts clean.
            DeleteQuietly(part);
            DeleteQuietly(stateFile);
            return TypedCommandDispatcher.Rejected(FileTransferReasonCodes.HashMismatch, "The downloaded file does not match its checksum. Nothing was replaced.");
        }

        try
        {
            File.Move(part, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TypedCommandDispatcher.Rejected(FileTransferReasonCodes.WriteFailed, $"The file could not be put in place (is it open in another program?): {ex.Message}");
        }

        DeleteQuietly(stateFile);
        clock.Stop();
        var mbps = clock.Elapsed.TotalSeconds > 0 ? (size - resumedBytes) / 1048576d / clock.Elapsed.TotalSeconds : 0;
        _logger.LogInformation(
            "file.fetch {TransferId}: {Bytes} bytes to {Destination} in {Ms} ms ({Mbps:F2} MB/s, {Parallel} parallel, ranged={Ranged}, resumed {Resumed} bytes).",
            p.TransferId, size, destination, clock.ElapsedMilliseconds, mbps, parallel, ranged, resumedBytes);

        return new TypedCommandAcceptance
        {
            Accepted = true,
            Message = "File copied to the server.",
            Data = new FileFetchResult
            {
                TransferId = p.TransferId!,
                DestinationPath = destination,
                Bytes = size,
                Sha256 = actualSha,
                ElapsedMs = clock.ElapsedMilliseconds,
                Parallel = ranged ? parallel : 1,
                Ranged = ranged,
                ResumedBytes = resumedBytes
            }
        };
    }

    /// <summary>One-byte range request: 206 with the right total = parallel ranges work.</summary>
    private async Task<bool> SupportsRangesAsync(Uri url, long size, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = NewRequest(url, 0, 0);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _options.ChunkTimeoutSeconds)));
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    return response.Content.Headers.ContentRange is { HasLength: true } range && range.Length == size;
                }

                if (response.IsSuccessStatusCode) return false;
                if (!IsRetryable(response.StatusCode) || attempt >= _options.ChunkAttempts)
                {
                    throw new FetchException(FileTransferReasonCodes.DownloadFailed, $"The file could not be read from CloudOrc (HTTP {(int)response.StatusCode}).");
                }
            }
            catch (Exception ex) when (IsTransient(ex, ct) && attempt < _options.ChunkAttempts)
            {
                _logger.LogDebug("file.fetch probe attempt {Attempt} failed: {Error}", attempt, ex.Message);
            }
            catch (Exception ex) when (IsTransient(ex, ct))
            {
                throw new FetchException(FileTransferReasonCodes.DownloadFailed, $"CloudOrc could not be reached from the server: {ex.Message}");
            }

            await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
        }
    }

    private async Task<long> DownloadRangesAsync(Uri url, string part, string stateFile, long size, string sha, long chunk, int parallel, CancellationToken ct)
    {
        var count = (int)((size + chunk - 1) / chunk);
        var state = LoadState(stateFile);
        if (state is null || state.Size != size || state.Sha256 != sha || state.ChunkBytes != chunk || !File.Exists(part))
        {
            // nothing usable from an earlier attempt
            DeleteQuietly(part);
            state = new TransferState { Size = size, Sha256 = sha, ChunkBytes = chunk };
        }

        var done = new HashSet<int>(state.Done.Where(i => i >= 0 && i < count));
        var resumed = done.Sum(i => ChunkLength(i, chunk, size));
        var pending = Enumerable.Range(0, count).Where(i => !done.Contains(i)).ToList();
        var stateLock = new object();
        var lastSave = Stopwatch.StartNew();

        using (var handle = File.OpenHandle(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous))
        {
            if (RandomAccess.GetLength(handle) != size) RandomAccess.SetLength(handle, size);
            TryHide(part);

            try
            {
                await Parallel.ForEachAsync(pending, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, async (index, token) =>
                {
                    var offset = index * chunk;
                    var length = ChunkLength(index, chunk, size);
                    await DownloadChunkAsync(url, handle, offset, length, token).ConfigureAwait(false);
                    lock (stateLock)
                    {
                        done.Add(index);
                        if (lastSave.ElapsedMilliseconds >= 1000)
                        {
                            RandomAccess.FlushToDisk(handle);
                            SaveState(stateFile, state with { Done = [.. done] });
                            lastSave.Restart();
                        }
                    }
                }).ConfigureAwait(false);
            }
            finally
            {
                // also when a part failed: the next attempt resumes from every part that did arrive
                RandomAccess.FlushToDisk(handle);
                lock (stateLock)
                {
                    SaveState(stateFile, state with { Done = [.. done] });
                }
            }
        }

        return resumed;
    }

    private async Task DownloadChunkAsync(Uri url, Microsoft.Win32.SafeHandles.SafeFileHandle handle, long offset, long length, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(length, 1024 * 1024));
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var request = NewRequest(url, offset, offset + length - 1);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, _options.ChunkTimeoutSeconds)));
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.PartialContent)
                    {
                        if (!IsRetryable(response.StatusCode) || attempt >= _options.ChunkAttempts)
                        {
                            throw new FetchException(FileTransferReasonCodes.DownloadFailed, $"Part at {offset} could not be read (HTTP {(int)response.StatusCode}).");
                        }

                        throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                    }

                    if (response.Content.Headers.ContentRange is not { From: { } from, To: { } to } || from != offset || to != offset + length - 1)
                    {
                        throw new FetchException(FileTransferReasonCodes.DownloadFailed, $"The server returned the wrong part for {offset}.");
                    }

                    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    long written = 0;
                    while (written < length)
                    {
                        var want = (int)Math.Min(buffer.Length, length - written);
                        var read = await stream.ReadAsync(buffer.AsMemory(0, want), timeout.Token).ConfigureAwait(false);
                        if (read == 0) throw new IOException($"Connection closed after {written} of {length} bytes.");
                        await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), offset + written, timeout.Token).ConfigureAwait(false);
                        written += read;
                    }

                    return;
                }
                catch (Exception ex) when (IsTransient(ex, ct) && attempt < _options.ChunkAttempts)
                {
                    _logger.LogDebug("file.fetch part {Offset} attempt {Attempt} failed: {Error}", offset, attempt, ex.Message);
                }
                catch (Exception ex) when (IsTransient(ex, ct))
                {
                    throw new FetchException(FileTransferReasonCodes.DownloadFailed, $"The connection to CloudOrc kept failing: {ex.Message}");
                }

                await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Server without range support: one stream, retried from the start.</summary>
    private async Task DownloadWholeAsync(Uri url, string part, long size, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if (!IsRetryable(response.StatusCode) || attempt >= _options.ChunkAttempts)
                    {
                        throw new FetchException(FileTransferReasonCodes.DownloadFailed, $"The file could not be read from CloudOrc (HTTP {(int)response.StatusCode}).");
                    }

                    throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                }

                await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous))
                {
                    await source.CopyToAsync(target, 1024 * 1024, ct).ConfigureAwait(false);
                }

                TryHide(part);
                return;
            }
            catch (Exception ex) when (IsTransient(ex, ct) && attempt < _options.ChunkAttempts)
            {
                _logger.LogDebug("file.fetch single-stream attempt {Attempt} failed: {Error}", attempt, ex.Message);
            }
            catch (Exception ex) when (IsTransient(ex, ct))
            {
                throw new FetchException(FileTransferReasonCodes.DownloadFailed, $"The connection to CloudOrc kept failing: {ex.Message}");
            }

            await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
        }
    }

    private static HttpRequestMessage NewRequest(Uri url, long from, long to)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url)
        {
            // one TCP connection per range - see the class summary
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.Range = new RangeHeaderValue(from, to);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        return request;
    }

    private static long ChunkLength(int index, long chunk, long size) => Math.Min(chunk, size - (index * chunk));

    private static bool IsRetryable(HttpStatusCode code) =>
        code is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)code >= 500;

    /// <summary>Network trouble worth another try; the caller's own cancellation is not.</summary>
    private static bool IsTransient(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or IOException or TaskCanceledException or OperationCanceledException
        && ex is not FetchException;

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt - 1)));

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // ------------------------------------------------------------------ resume state

    internal sealed record TransferState
    {
        public long Size { get; init; }
        public string Sha256 { get; init; } = string.Empty;
        public long ChunkBytes { get; init; }
        public int[] Done { get; init; } = [];
    }

    private static TransferState? LoadState(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<TransferState>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void SaveState(string path, TransferState state)
    {
        try
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, path, overwrite: true);
            TryHide(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // resume information is best effort; the transfer itself goes on
        }
    }

    private static void TryHide(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows()) File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _slots.Dispose();
    }

    private sealed class FetchException(string reasonCode, string message) : Exception(message)
    {
        public string ReasonCode { get; } = reasonCode;
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,80}$")]
    private static partial Regex TransferIdPattern();

    [GeneratedRegex("^[A-Fa-f0-9]{64}$")]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex(@"^[A-Za-z]:\\[^\\/]")]
    private static partial Regex DrivePathPattern();
}
