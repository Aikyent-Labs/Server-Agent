using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.FileTransfer;
using CloudOrc.ControlAgent.Backup;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.FileTransfer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tests.FileTransfer;

public sealed class FileFetchHandlerTests : IDisposable
{
    private const string Url = "http://localhost/api/v1/internal/tally-backup-staging/up-1/file.bin?sig=x";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cevfetch-" + Guid.NewGuid().ToString("N"));

    public FileFetchHandlerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ------------------------------------------------------------------ fake staging server

    /// <summary>Serves one byte array like the backend staging route (Range -> 206), with optional faults.</summary>
    private sealed class FakeStaging(byte[] data) : HttpMessageHandler
    {
        public bool SupportRanges { get; set; } = true;
        /// <summary>Range start offsets that fail (connection drop) this many more times.</summary>
        public ConcurrentDictionary<long, int> FailOffsets { get; } = new();
        /// <summary>Offsets that always fail (simulates the network being down for good).</summary>
        public HashSet<long> DeadOffsets { get; } = [];
        public byte[] Data { get; set; } = data;
        public ConcurrentQueue<(long From, long To)> Served { get; } = new();
        public ConcurrentBag<Version> Versions { get; } = [];
        private int _inFlight;
        public int MaxInFlight;
        public TimeSpan Delay { get; set; } = TimeSpan.Zero;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Versions.Add(request.Version);
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = MaxInFlight) && Interlocked.CompareExchange(ref MaxInFlight, now, seen) != seen)
            {
            }

            try
            {
                if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
                var range = request.Headers.Range?.Ranges.FirstOrDefault();
                if (!SupportRanges || range is null)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) };
                }

                var from = range.From ?? 0;
                var to = Math.Min(range.To ?? Data.Length - 1, Data.Length - 1);
                if (DeadOffsets.Contains(from)) throw new HttpRequestException("network is down");
                if (FailOffsets.TryGetValue(from, out var left) && left > 0)
                {
                    FailOffsets[from] = left - 1;
                    throw new HttpRequestException("connection reset");
                }

                Served.Enqueue((from, to));
                var content = new ByteArrayContent(Data, (int)from, (int)(to - from + 1));
                content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, Data.Length);
                return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    private static byte[] RandomBytes(int n)
    {
        var b = new byte[n];
        new Random(42).NextBytes(b);
        return b;
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static FileFetchHandler Handler(HttpMessageHandler http, Action<FileFetchOptions>? tune = null)
    {
        var o = new FileFetchOptions { AllowLoopbackHttp = true, ChunkAttempts = 4, ChunkTimeoutSeconds = 10, QueueWaitSeconds = 5 };
        tune?.Invoke(o);
        return new FileFetchHandler(
            Options.Create(o),
            Options.Create(new BackendConnectionOptions { Url = "wss://api-uat.cloudorc.example/agent" }),
            NullLogger<FileFetchHandler>.Instance,
            http);
    }

    /// <summary>The envelope the backend sends: the exact signed parameter text in "parametersJson".</summary>
    private static TypedCommandContext Command(FileFetchParameters p)
    {
        var id = "cmd-" + Guid.NewGuid().ToString("N");
        var raw = JsonSerializer.Serialize(new
        {
            type = "COMMAND", commandId = id, commandType = FileTransferCommandTypes.Fetch, commandVersion = "1.0",
            parametersJson = JsonSerializer.Serialize(p)
        });
        return new(id, null, FileTransferCommandTypes.Fetch, "1.0", "test", raw);
    }

    private FileFetchParameters Params(byte[] data, string name = "file.bin", long chunk = 256 * 1024, int parallel = 6) => new()
    {
        TransferId = "t-1",
        Url = Url,
        DestinationPath = Path.Combine(_dir, "sub", name),
        SizeBytes = data.Length,
        Sha256 = Sha(data),
        ChunkBytes = chunk,
        Parallel = parallel
    };

    // ------------------------------------------------------------------ downloads

    [Fact]
    public async Task DownloadsInParallelRanges_AndPutsTheVerifiedFileInPlace()
    {
        var data = RandomBytes(3 * 1024 * 1024 + 123); // 13 parts of 256 KiB
        var server = new FakeStaging(data) { Delay = TimeSpan.FromMilliseconds(30) };
        using var handler = Handler(server);
        var p = Params(data);

        var result = await handler.HandleAsync(Command(p), CancellationToken.None);

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(data, await File.ReadAllBytesAsync(p.DestinationPath!));
        Assert.False(File.Exists(p.DestinationPath + ".cevpart"));
        Assert.False(File.Exists(p.DestinationPath + ".cevpart.json"));
        Assert.True(server.MaxInFlight > 1, $"expected parallel requests, max in flight was {server.MaxInFlight}");
        Assert.True(server.MaxInFlight <= 6);
        Assert.All(server.Versions, v => Assert.Equal(HttpVersion.Version11, v));
        var info = Assert.IsType<FileFetchResult>(result.Data);
        Assert.True(info.Ranged);
        Assert.Equal(data.Length, info.Bytes);
        Assert.Equal(0, info.ResumedBytes);
    }

    [Fact]
    public async Task ADroppedConnection_IsRetried_OnlyForThatPart()
    {
        var data = RandomBytes(1024 * 1024);
        var server = new FakeStaging(data);
        server.FailOffsets[256 * 1024] = 2; // part 2 fails twice, then works
        using var handler = Handler(server);
        var p = Params(data);

        var result = await handler.HandleAsync(Command(p), CancellationToken.None);

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(data, await File.ReadAllBytesAsync(p.DestinationPath!));
        Assert.Equal(1, server.Served.Count(r => r.From == 256 * 1024));
    }

    [Fact]
    public async Task WhenTheNetworkStaysDown_ANewCommandResumes_WithoutDownloadingFinishedPartsAgain()
    {
        var data = RandomBytes(2 * 1024 * 1024); // 8 parts
        var server = new FakeStaging(data);
        var lastPart = 7L * 256 * 1024;
        server.DeadOffsets.Add(lastPart);
        using var handler = Handler(server, o => o.ChunkAttempts = 2);
        var p = Params(data);

        var first = await handler.HandleAsync(Command(p), CancellationToken.None);
        Assert.False(first.Accepted);
        Assert.Equal(FileTransferReasonCodes.DownloadFailed, first.ReasonCode);
        Assert.False(File.Exists(p.DestinationPath!));
        Assert.True(File.Exists(p.DestinationPath + ".cevpart"));
        Assert.True(File.Exists(p.DestinationPath + ".cevpart.json"));

        // network back: the backend sends the command again
        server.DeadOffsets.Clear();
        var servedBefore = server.Served.Count;
        var second = await handler.HandleAsync(Command(p), CancellationToken.None);

        Assert.True(second.Accepted, second.Message);
        Assert.Equal(data, await File.ReadAllBytesAsync(p.DestinationPath!));
        var info = Assert.IsType<FileFetchResult>(second.Data);
        Assert.Equal(7L * 256 * 1024, info.ResumedBytes);
        // only the probe and the missing part were fetched again
        Assert.Equal(new long[] { 0, lastPart }, server.Served.Skip(servedBefore).Select(r => r.From).OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task AChangedFile_IsNotResumed_FromAnOlderPartialDownload()
    {
        var oldData = RandomBytes(1024 * 1024);
        var server = new FakeStaging(oldData);
        server.DeadOffsets.Add(3L * 256 * 1024);
        using var handler = Handler(server, o => o.ChunkAttempts = 1);
        var p = Params(oldData);
        Assert.False((await handler.HandleAsync(Command(p), CancellationToken.None)).Accepted);

        var newData = oldData.Select(b => (byte)(b ^ 0xFF)).ToArray();
        server.Data = newData;
        server.DeadOffsets.Clear();
        var result = await handler.HandleAsync(Command(Params(newData)), CancellationToken.None);

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(newData, await File.ReadAllBytesAsync(p.DestinationPath!));
        Assert.Equal(0, Assert.IsType<FileFetchResult>(result.Data).ResumedBytes);
    }

    [Fact]
    public async Task AWrongChecksum_IsRejected_AndNothingIsReplaced()
    {
        var data = RandomBytes(600 * 1024);
        var server = new FakeStaging(data);
        using var handler = Handler(server);
        var p = Params(data);
        Directory.CreateDirectory(Path.GetDirectoryName(p.DestinationPath!)!);
        await File.WriteAllTextAsync(p.DestinationPath!, "the old file");

        var bad = new FileFetchParameters
        {
            TransferId = p.TransferId, Url = p.Url, DestinationPath = p.DestinationPath, SizeBytes = p.SizeBytes,
            Sha256 = new string('0', 64), ChunkBytes = p.ChunkBytes, Parallel = p.Parallel
        };
        var result = await handler.HandleAsync(Command(bad), CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(FileTransferReasonCodes.HashMismatch, result.ReasonCode);
        Assert.Equal("the old file", await File.ReadAllTextAsync(p.DestinationPath!));
        Assert.False(File.Exists(p.DestinationPath + ".cevpart"));
        Assert.False(File.Exists(p.DestinationPath + ".cevpart.json"));
    }

    [Fact]
    public async Task AServerWithoutRangeSupport_StillWorks_AsOneStream()
    {
        var data = RandomBytes(700 * 1024);
        var server = new FakeStaging(data) { SupportRanges = false };
        using var handler = Handler(server);
        var p = Params(data);

        var result = await handler.HandleAsync(Command(p), CancellationToken.None);

        Assert.True(result.Accepted, result.Message);
        Assert.Equal(data, await File.ReadAllBytesAsync(p.DestinationPath!));
        Assert.False(Assert.IsType<FileFetchResult>(result.Data).Ranged);
    }

    [Fact]
    public async Task AnEmptyFile_IsCreated()
    {
        var server = new FakeStaging([]);
        using var handler = Handler(server);
        var p = Params([]);

        var result = await handler.HandleAsync(Command(p), CancellationToken.None);

        Assert.True(result.Accepted, result.Message);
        Assert.Empty(await File.ReadAllBytesAsync(p.DestinationPath!));
    }

    [Fact]
    public async Task AnExistingFile_IsOverwritten()
    {
        var data = RandomBytes(300 * 1024);
        using var handler = Handler(new FakeStaging(data));
        var p = Params(data);
        Directory.CreateDirectory(Path.GetDirectoryName(p.DestinationPath!)!);
        await File.WriteAllTextAsync(p.DestinationPath!, "older version");

        Assert.True((await handler.HandleAsync(Command(p), CancellationToken.None)).Accepted);
        Assert.Equal(data, await File.ReadAllBytesAsync(p.DestinationPath!));
    }

    // ------------------------------------------------------------------ safety

    [Theory]
    [InlineData(@"\\server\share\x.bin")]
    [InlineData(@"E:\data\..\..\Windows\x.bin")]
    [InlineData(@"relative\x.bin")]
    [InlineData(@"E:\data\x.bin:stream")]
    [InlineData(@"C:\Windows\System32\evil.dll")]
    [InlineData(@"C:\Program Files\CloudOrc\agent.exe")]
    [InlineData(@"C:\ProgramData\CloudOrc\ControlAgent\state.db")]
    [InlineData(@"E:\data\x.bin.cevpart")]
    [InlineData(@"E:\data\x.bin ")]
    [InlineData(@"E:\")]
    public void UnsafeDestinations_AreRefused(string path) => Assert.NotNull(FileFetchHandler.CheckDestination(path));

    [Theory]
    [InlineData(@"E:\2047977301\CEVIOUS0072-7301\CloudDrive\ExportData\report.docx")]
    [InlineData(@"D:\Customers\A B\file (1).zip")]
    public void WorkspaceDestinations_AreAllowed(string path) => Assert.Null(FileFetchHandler.CheckDestination(path));

    [Theory]
    [InlineData("https://api-uat.cloudorc.example/x", true)]
    [InlineData("https://api.cloudorc.example/x", true)]
    [InlineData("https://cloudorc.example/x", true)]
    [InlineData("http://api-uat.cloudorc.example/x", false)]
    [InlineData("https://evil.example/x", false)]
    [InlineData("https://cloudorc.example.evil.com/x", false)]
    public void OnlyTheCloudOrcApi_IsAllowed(string url, bool allowed) =>
        Assert.Equal(allowed, FileFetchHandler.IsHostAllowed(new Uri(url), "wss://api-uat.cloudorc.example/agent", null, allowLoopbackHttp: false));

    [Fact]
    public async Task AForeignHost_IsRejected_BeforeAnyDownload()
    {
        var server = new FakeStaging(RandomBytes(10));
        using var handler = Handler(server, o => o.AllowLoopbackHttp = false);
        var p = Params(RandomBytes(10));

        var result = await handler.HandleAsync(Command(p), CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Equal(FileTransferReasonCodes.HostNotAllowed, result.ReasonCode);
        Assert.Empty(server.Served);
    }

    [Fact]
    public void BadParameters_AreRejected()
    {
        var ok = new FileFetchParameters { TransferId = "t", Url = "https://a.example/x", DestinationPath = @"E:\x", SizeBytes = 1, Sha256 = new string('a', 64) };
        Assert.Null(FileFetchHandler.Validate(ok, 100));
        Assert.NotNull(FileFetchHandler.Validate(null, 100));
        Assert.NotNull(FileFetchHandler.Validate(new FileFetchParameters { TransferId = "t x", Url = ok.Url, DestinationPath = ok.DestinationPath, Sha256 = ok.Sha256 }, 100));
        Assert.NotNull(FileFetchHandler.Validate(new FileFetchParameters { TransferId = "t", Url = "ftp://a/x", DestinationPath = ok.DestinationPath, Sha256 = ok.Sha256 }, 100));
        Assert.NotNull(FileFetchHandler.Validate(new FileFetchParameters { TransferId = "t", Url = ok.Url, DestinationPath = ok.DestinationPath, Sha256 = "abc" }, 100));
        Assert.NotNull(FileFetchHandler.Validate(new FileFetchParameters { TransferId = "t", Url = ok.Url, DestinationPath = ok.DestinationPath, Sha256 = ok.Sha256, SizeBytes = 101 }, 100));
        Assert.NotNull(FileFetchHandler.Validate(new FileFetchParameters { TransferId = "t", Url = ok.Url, DestinationPath = ok.DestinationPath, Sha256 = ok.Sha256, Parallel = 40 }, 100));
    }

    [Fact]
    public async Task TransfersBeyondTheLimit_WaitForASlot_InsteadOfAllRunningAtOnce()
    {
        var data = RandomBytes(256 * 1024);
        var server = new FakeStaging(data) { Delay = TimeSpan.FromMilliseconds(150) };
        using var handler = Handler(server, o => o.MaxConcurrentTransfers = 1);

        var tasks = Enumerable.Range(0, 3).Select(i =>
        {
            var p = Params(data, $"f{i}.bin", parallel: 1);
            return handler.HandleAsync(Command(p), CancellationToken.None);
        }).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.Accepted, r.Message));
        Assert.Equal(1, server.MaxInFlight);
    }

    // ------------------------------------------------------------------ wiring

    [Fact]
    public void TheCommand_IsRouted_AndTheCapabilityIsAdvertised()
    {
        Assert.True(FileTransferCommandTypes.IsFileTransfer("file.fetch"));
        var paths = new BackupPaths(Options.Create(new ControlAgentOptions { DataDirectory = Path.GetTempPath() }), Options.Create(new BackupOptions { Enabled = false }));
        var caps = new AgentCapabilitiesProvider(Options.Create(new BackupOptions { Enabled = false }), paths);
        Assert.Contains(FileTransferCapabilities.FetchV1, caps.Capabilities);
    }
}
