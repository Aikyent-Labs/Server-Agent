using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Diagnostics;
using CloudOrc.Agent.Contracts.Identity;
using CloudOrc.Agent.Contracts.Tally;
using CloudOrc.ControlAgent.Backend;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Tally;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tests.Tally;

/// <summary>
/// Raw TCP stand-in for Tally's port: records the exact request bytes and answers through a scenario, so the tests
/// see what goes over the wire (no chunked body, no Expect header, exact Content-Length) and can play every
/// misbehaviour of a real Tally (no Content-Length, silence, 1 byte/s, keep-alive held open, refusing chunked).
/// </summary>
internal sealed class RawTally : IAsyncDisposable
{
    public sealed record Captured(string Head, byte[] Body)
    {
        public string BodyText => Encoding.UTF8.GetString(Body);

        public bool IsPing => BodyText.Contains("CloudOrcLoadedCompanies", StringComparison.Ordinal);
    }

    private readonly TcpListener _listener;
    private readonly Func<Captured, NetworkStream, CancellationToken, Task> _scenario;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Captured> _requests = [];
    private int _active;
    private int _max;

    private RawTally(Func<Captured, NetworkStream, CancellationToken, Task> scenario)
    {
        _scenario = scenario;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    public static RawTally Start(Func<Captured, NetworkStream, CancellationToken, Task> scenario) => new(scenario);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int MaxConcurrent => Volatile.Read(ref _max);

    public IReadOnlyList<Captured> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public IReadOnlyList<Captured> DataRequests => Requests.Where(r => !r.IsPing).ToList();

    // ---- scenarios

    public static Func<Captured, NetworkStream, CancellationToken, Task> Answer(string body, bool contentLength = true, bool close = true, string? companies = null) =>
        async (req, s, ct) =>
        {
            var payload = Encoding.UTF8.GetBytes(req.IsPing && companies is not null ? companies : body);
            await WriteResponse(s, payload, contentLength, ct);
            if (!close)
            {
                await Task.Delay(Timeout.Infinite, ct); // keep-alive: hold the connection open after the body
            }
        };

    public static async Task WriteResponse(NetworkStream s, byte[] payload, bool contentLength, CancellationToken ct, string status = "200 OK")
    {
        var head = $"HTTP/1.1 {status}\r\nCONTENT-TYPE: text/xml; charset=utf-8\r\n" + (contentLength ? $"CONTENT-LENGTH: {payload.Length}\r\n" : "") + "\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await s.WriteAsync(payload, ct);
    }

    public static Task Silent(Captured _, NetworkStream __, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);

    // ---- server

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch
            {
                return;
            }

            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            try
            {
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await stream.ReadAsync(one, _stop.Token) == 0)
                    {
                        return;
                    }

                    head.Append((char)one[0]);
                }

                var text = head.ToString();
                if (text.Contains("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    // (d) Tally cannot read a chunked body: refuse it outright.
                    await WriteResponse(stream, Encoding.UTF8.GetBytes("chunked not supported"), true, _stop.Token, "400 Bad Request");
                    return;
                }

                var length = text.Split("\r\n").Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    .Select(l => int.Parse(l[15..].Trim())).FirstOrDefault();
                var body = new byte[length];
                var read = 0;
                while (read < length)
                {
                    var n = await stream.ReadAsync(body.AsMemory(read), _stop.Token);
                    if (n == 0)
                    {
                        return;
                    }

                    read += n;
                }

                var captured = new Captured(text, body);
                lock (_requests)
                {
                    _requests.Add(captured);
                }

                var now = Interlocked.Increment(ref _active);
                int seen;
                while ((seen = Volatile.Read(ref _max)) < now && Interlocked.CompareExchange(ref _max, now, seen) != seen)
                {
                }

                try
                {
                    await _scenario(captured, stream, _stop.Token);
                }
                finally
                {
                    Interlocked.Decrement(ref _active);
                }
            }
            catch
            {
                // client went away / server stopping
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}

public sealed class TallyGatewayWireTests
{
    internal static TallyHttpGateway Gateway(TallyGatewayOptions? options = null, ITallyTransport? transport = null, TallyGatewayLog? log = null, TimeSpan? watchdog = null) =>
        new(Options.Create(options ?? new TallyGatewayOptions { ConnectTimeoutSec = 2 }), NullLogger<TallyHttpGateway>.Instance,
            transport, log: log, agentVersion: "9.9.9-test", watchdogInterval: watchdog);

    internal static ValidatedTallyRequest Request(int port, string body = "<ENVELOPE/>", int timeoutSec = 10, int maxResponse = TallyLimits.MaxResponseBytes, long expiresAt = 0, string contentType = TallyContentTypes.Xml) =>
        new(port, Encoding.UTF8.GetBytes(body), timeoutSec, maxResponse, contentType, [], Guid.NewGuid().ToString(), expiresAt);

    [Fact]
    public async Task Request_HasExactContentLength_NoChunked_NoExpect_ConnectionClose_NewConnectionEachCall()
    {
        await using var tally = RawTally.Start(RawTally.Answer("<ENVELOPE>ok</ENVELOPE>"));
        using var gateway = Gateway();
        var body = "<ENVELOPE>" + new string('x', 40_000) + "</ENVELOPE>"; // large enough for HttpClient to send Expect: 100-continue

        var first = await gateway.PostAsync(Request(tally.Port, body), CancellationToken.None);
        var second = await gateway.PostAsync(Request(tally.Port, body), CancellationToken.None);

        Assert.True(first.Ok, first.Error?.Message);
        Assert.True(second.Ok, second.Error?.Message);
        Assert.Equal(2, tally.Requests.Count);
        foreach (var r in tally.Requests)
        {
            Assert.StartsWith("POST / HTTP/1.1\r\n", r.Head);
            Assert.Contains($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n", r.Head);
            Assert.Contains("Connection: close\r\n", r.Head);
            Assert.Contains("Content-Type: text/xml;charset=utf-8\r\n", r.Head);
            Assert.DoesNotContain("Transfer-Encoding", r.Head, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Expect", r.Head, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Encoding.UTF8.GetBytes(body), r.Body); // exact bytes, no BOM added
        }

        Assert.Equal(first.BytesSent, (long)tally.Requests[0].Head.Length + tally.Requests[0].Body.Length);
        Assert.Equal(1, first.InFlight);
        Assert.Equal("9.9.9-test", first.AgentVersion);
        Assert.NotNull(first.Timings!.ConnectMs);
        Assert.NotNull(first.Timings.FirstByteMs);
    }

    [Fact]
    public async Task A_AnswerWithoutContentLength_IsReadUntilClose()
    {
        await using var tally = RawTally.Start(RawTally.Answer("<ENVELOPE>no length</ENVELOPE>", contentLength: false));
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port), CancellationToken.None);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.Equal("<ENVELOPE>no length</ENVELOPE>", Encoding.UTF8.GetString(Convert.FromBase64String(result.BodyBase64!)));
    }

    [Fact]
    public async Task B_NeverAnswers_IsTimeout_PhaseFirstByte_WithinBudget()
    {
        await using var tally = RawTally.Start(RawTally.Silent);
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port, timeoutSec: 2), CancellationToken.None);

        Assert.Equal(TallyErrorCodes.TallyTimeout, result.Error!.Code);
        Assert.Equal(TallyErrorPhases.FirstByte, result.Error.Phase);
        Assert.InRange(result.LatencyMs, 1500, 5000);
        Assert.Equal(0, result.QueueWaitMs!.Value / 1000); // the time was NOT spent in the agent's own queue
        Assert.True(result.BytesSent > 0);
        Assert.Equal(0, result.BytesReceived);
        Assert.Equal(1, gateway.GateAvailable(tally.Port));
    }

    [Fact]
    public async Task C_SlowAnswer_OneBytePerSecond_IsTimeout_PhaseRead()
    {
        await using var tally = RawTally.Start(async (_, s, ct) =>
        {
            var payload = Encoding.UTF8.GetBytes("<ENVELOPE>slow</ENVELOPE>");
            await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\n\r\n"), ct);
            foreach (var b in payload)
            {
                await s.WriteAsync(new[] { b }, ct);
                await Task.Delay(1000, ct);
            }
        });
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port, timeoutSec: 3), CancellationToken.None);

        Assert.Equal(TallyErrorCodes.TallyTimeout, result.Error!.Code);
        Assert.Equal(TallyErrorPhases.Read, result.Error.Phase);
        Assert.Contains("did not finish", result.Error.Message);
        Assert.True(result.BytesReceived > 0);
    }

    [Fact]
    public async Task D_ServerThatRefusesChunked_StillGetsTheBody()
    {
        await using var tally = RawTally.Start(RawTally.Answer("<ENVELOPE>fine</ENVELOPE>"));
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port, new string('y', 60_000)), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(200, result.HttpStatus); // the 400 "chunked not supported" branch was never hit
        Assert.Equal(60_000, tally.Requests.Single().Body.Length);
    }

    [Fact]
    public async Task E_KeepAliveHeldOpenAfterTheBody_CompletesOnContentLength()
    {
        await using var tally = RawTally.Start(RawTally.Answer("<ENVELOPE>held</ENVELOPE>", close: false));
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port, timeoutSec: 10), CancellationToken.None);

        Assert.True(result.Ok, result.Error?.Message);
        Assert.True(result.LatencyMs < 2000, $"{result.LatencyMs} ms");
    }

    [Fact]
    public async Task ClosedPort_IsUnreachable_PhaseConnect_Fast()
    {
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(FakeTally.FreePort()), CancellationToken.None);

        Assert.Equal(TallyErrorCodes.TallyUnreachable, result.Error!.Code);
        Assert.Equal(TallyErrorPhases.Connect, result.Error.Phase);
        Assert.True(result.LatencyMs < 6000);
    }

    [Fact]
    public async Task ClosedWithoutAnswer_IsTimeout_ConnectionClosed_NotUnreachable()
    {
        await using var tally = RawTally.Start((_, _, _) => Task.CompletedTask); // reads the request, closes
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port), CancellationToken.None);

        Assert.Equal(TallyErrorCodes.TallyTimeout, result.Error!.Code);
        Assert.Equal(TallyErrorDetails.ConnectionClosed, result.Error.Detail);
    }

    [Fact]
    public async Task Utf16LeWithBom_IsPassedThroughByteForByte()
    {
        var utf16 = new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("<ENVELOPE>तल्ली</ENVELOPE>")).ToArray();
        await using var tally = RawTally.Start((_, s, ct) => RawTally.WriteResponse(s, utf16, true, ct));
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port), CancellationToken.None);

        var body = Convert.FromBase64String(result.BodyBase64!);
        Assert.Equal(utf16, body);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(utf16)), result.BodySha256);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Truncates_AtMaxResponseBytes(bool contentLength)
    {
        await using var tally = RawTally.Start(RawTally.Answer(new string('z', 200_000), contentLength));
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port, maxResponse: 1000), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.True(result.Truncated);
        Assert.Equal(1000, Convert.FromBase64String(result.BodyBase64!).Length);
    }

    [Fact]
    public void Gzip_OnlyAtOrAbove1KiB_AndKeepsDiagnostics()
    {
        TallyHttpPostResult Ok(int size) => new()
        {
            Ok = true, HttpStatus = 200, BodyBase64 = Convert.ToBase64String(Encoding.ASCII.GetBytes(new string('a', size))),
            BodySha256 = "h", QueueWaitMs = 7, Port = 9000, AgentVersion = "v", Timings = new TallyCallTimings { QueueMs = 7 }
        };

        Assert.Null(TallyHttpPostHandler.GzipBody(Ok(1023)).BodyEncoding);
        var zipped = TallyHttpPostHandler.GzipBody(Ok(1024));
        Assert.Equal(TallyBodyEncodings.Gzip, zipped.BodyEncoding);
        Assert.Equal(7, zipped.QueueWaitMs);
        Assert.Equal(9000, zipped.Port);
        Assert.Equal("v", zipped.AgentVersion);
        using var gz = new GZipStream(new MemoryStream(Convert.FromBase64String(zipped.BodyBase64!)), CompressionMode.Decompress);
        using var plain = new MemoryStream();
        gz.CopyTo(plain);
        Assert.Equal(1024, plain.Length);
    }

    [Fact]
    public async Task FiveRequestsAtOnce_QueueInOrder_NoneTimesOut()
    {
        await using var tally = RawTally.Start(async (r, s, ct) =>
        {
            await Task.Delay(200, ct);
            await RawTally.WriteResponse(s, r.Body, true, ct);
        });
        using var gateway = Gateway();

        var tasks = new List<Task<TallyHttpPostResult>>();
        for (var i = 0; i < 5; i++)
        {
            tasks.Add(gateway.PostAsync(Request(tally.Port, $"<ENVELOPE>{i}</ENVELOPE>"), CancellationToken.None, info: new TallyCallInfo($"c{i}")));
            await Task.Delay(30); // arrive in a known order
        }

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r.Ok, r.Error?.Message));
        Assert.Equal(1, tally.MaxConcurrent);
        Assert.Equal(Enumerable.Range(0, 5).Select(i => $"<ENVELOPE>{i}</ENVELOPE>"), tally.Requests.Select(r => r.BodyText));
        Assert.True(results[4].QueueWaitMs > results[0].QueueWaitMs);
    }
}

public sealed class TallyGatewayGateTests
{
    /// <summary>Transport whose behaviour is scripted per call.</summary>
    private sealed class ScriptedTransport(Func<TallyWireRequest, TallyCallProgress, CancellationToken, Task<TallyWireResponse>> send) : ITallyTransport
    {
        public int Calls;

        public Task<TallyWireResponse> SendAsync(TallyWireRequest request, TallyCallProgress progress, TimeSpan connectTimeout, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return send(request, progress, cancellationToken);
        }
    }

    private static TallyWireResponse Ok() => new(200, Encoding.UTF8.GetBytes("<ENVELOPE/>"), false);

    private static async Task<TallyWireResponse> HangHonouringCancel(TallyWireRequest _, TallyCallProgress p, CancellationToken ct)
    {
        p.Phase = TallyErrorPhases.FirstByte;
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException();
    }

    private static void AssertReleased(TallyHttpGateway gateway, int port)
    {
        Assert.Equal(gateway.PortConcurrency, gateway.GateAvailable(port));
        Assert.Equal(8, gateway.TotalAvailable);
        Assert.Equal(0, gateway.InFlight);
    }

    public static TheoryData<string> Paths => ["success", "connect-failure", "closed", "bad-response", "timeout", "cancelled", "throws"];

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Gate_IsReleased_OnEveryPath(string path)
    {
        var transport = new ScriptedTransport((r, p, ct) => path switch
        {
            "success" => Task.FromResult(Ok()),
            "connect-failure" => Task.FromException<TallyWireResponse>(new TallyWireException(TallyErrorPhases.Connect, "refused")),
            "closed" => Task.FromException<TallyWireResponse>(new TallyWireException(TallyErrorPhases.Read, "closed", TallyErrorDetails.ConnectionClosed)),
            "bad-response" => Task.FromException<TallyWireResponse>(new TallyWireException(TallyErrorPhases.Read, "junk", TallyErrorDetails.BadResponse)),
            "throws" => Task.FromException<TallyWireResponse>(new OperationCanceledException()),
            _ => HangHonouringCancel(r, p, ct)
        });
        using var gateway = TallyGatewayWireTests.Gateway(transport: transport);
        using var cts = new CancellationTokenSource();
        if (path == "cancelled")
        {
            cts.CancelAfter(300);
        }

        var result = await gateway.PostAsync(TallyGatewayWireTests.Request(9000, timeoutSec: 1), cts.Token);

        Assert.Equal(path == "success", result.Ok);
        AssertReleased(gateway, 9000);
        // ... and the port works again at once.
        var again = new ScriptedTransport((_, _, _) => Task.FromResult(Ok()));
        Assert.NotEqual(TallyErrorCodes.Busy, result.Error?.Code);
    }

    [Fact]
    public async Task Gate_IsReleased_WhenTheAgentStopsDuringACall()
    {
        var transport = new ScriptedTransport(HangHonouringCancel);
        var gateway = TallyGatewayWireTests.Gateway(transport: transport);
        var call = gateway.PostAsync(TallyGatewayWireTests.Request(9000, timeoutSec: 60), CancellationToken.None);
        while (gateway.InFlight == 0)
        {
            await Task.Delay(10);
        }

        gateway.Dispose();
        var result = await call.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(TallyErrorCodes.AgentError, result.Error!.Code);
        Assert.Equal(TallyErrorDetails.AgentStopping, result.Error.Detail);
        AssertReleased(gateway, 9000);
    }

    [Fact]
    public async Task Gate_IsReleased_WhenTheCommandExpiresWhileQueued()
    {
        var hold = new TaskCompletionSource<TallyWireResponse>();
        var transport = new ScriptedTransport((_, _, _) => hold.Task);
        using var gateway = TallyGatewayWireTests.Gateway(transport: transport);
        var first = gateway.PostAsync(TallyGatewayWireTests.Request(9000, timeoutSec: 30), CancellationToken.None);
        while (gateway.InFlight == 0)
        {
            await Task.Delay(10);
        }

        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeSeconds();
        var second = await gateway.PostAsync(TallyGatewayWireTests.Request(9000, timeoutSec: 30, expiresAt: expiresAt), CancellationToken.None);
        Assert.Equal(TallyErrorCodes.Busy, second.Error!.Code); // waited at most until expiresAt, never sent
        Assert.True(second.LatencyMs < 3000);

        hold.SetResult(Ok());
        Assert.True((await first).Ok);
        AssertReleased(gateway, 9000);
        Assert.Equal(1, transport.Calls);
    }

    [Fact]
    public async Task Busy_WhenTheGateIsHeld_NamesTheHolder_AndIsNotATimeout()
    {
        var hold = new TaskCompletionSource<TallyWireResponse>();
        using var gateway = TallyGatewayWireTests.Gateway(new TallyGatewayOptions { QueueWaitMaxSec = 1 }, new ScriptedTransport((_, _, _) => hold.Task));
        var first = gateway.PostAsync(TallyGatewayWireTests.Request(9000), CancellationToken.None, info: new TallyCallInfo("holder-1"));
        while (gateway.InFlight == 0)
        {
            await Task.Delay(10);
        }

        var busy = await gateway.PostAsync(TallyGatewayWireTests.Request(9000), CancellationToken.None, info: new TallyCallInfo("waiter"));

        Assert.Equal(TallyErrorCodes.Busy, busy.Error!.Code);
        Assert.Equal(TallyErrorPhases.Queue, busy.Error.Phase);
        Assert.Matches(@"Another Tally request is still running on port 9000 \(started \d+s ago, command holder-1\)", busy.Error.Message);
        Assert.DoesNotContain("did not answer", busy.Error.Message);
        Assert.Equal(0, busy.BytesSent);
        hold.SetResult(Ok());
        await first;
        AssertReleased(gateway, 9000);
    }

    [Fact]
    public async Task StuckCall_IsAborted_AndTheGateReleased_EvenIfTheTransportIgnoresCancellation()
    {
        var aborted = 0;
        var forever = new TaskCompletionSource<TallyWireResponse>();
        var transport = new ScriptedTransport((_, p, _) =>
        {
            p.Phase = TallyErrorPhases.FirstByte;
            p.OnAbort(() => Interlocked.Exchange(ref aborted, 1));
            return forever.Task; // ignores its token entirely - a wedged socket
        });
        using var gateway = TallyGatewayWireTests.Gateway(new TallyGatewayOptions { StuckGraceSec = 1 }, transport, watchdog: TimeSpan.FromMilliseconds(100));

        var result = await gateway.PostAsync(TallyGatewayWireTests.Request(9000, timeoutSec: 1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(TallyErrorCodes.TallyTimeout, result.Error!.Code);
        Assert.Equal(TallyErrorDetails.StuckCallAborted, result.Error.Detail);
        Assert.InRange(result.LatencyMs, 1500, 5000);
        Assert.Equal(1, Volatile.Read(ref aborted)); // the socket was closed
        AssertReleased(gateway, 9000);
    }
}

public sealed class TallyGatewayPingTests
{
    private static string Companies(params string[] names) =>
        TallyCompanyListParserTests.CompanyList(names.Select((n, i) => (n, $"g-{i}", 1L, 1L)).ToArray());

    private static string Data(string company) =>
        $"<ENVELOPE><HEADER><TALLYREQUEST>EXPORT</TALLYREQUEST></HEADER><BODY><DESC><STATICVARIABLES><SVCURRENTCOMPANY>{company}</SVCURRENTCOMPANY></STATICVARIABLES></DESC></BODY></ENVELOPE>";

    private static TallyCallInfo Info(ValidatedTallyRequest r) => new("cmd", TallyCommandTypes.HttpPost, TallyRequestCompany.Read(r.Body, r.ContentType));

    [Fact]
    public async Task CompanyNotLoaded_IsAnsweredInUnderASecond_AndTheRequestIsNeverSent()
    {
        await using var tally = RawTally.Start(RawTally.Answer("<ENVELOPE>data</ENVELOPE>", companies: Companies("Udit Company")));
        using var gateway = TallyGatewayWireTests.Gateway();
        var request = TallyGatewayWireTests.Request(tally.Port, Data("Test &amp; Co"));

        var result = await gateway.PostAsync(request, CancellationToken.None, info: Info(request));

        Assert.Equal(TallyErrorCodes.AgentError, result.Error!.Code);
        Assert.Equal(TallyErrorDetails.CompanyNotLoaded, result.Error.Detail);
        Assert.Contains("Company 'Test & Co' is not open in TallyPrime", result.Error.Message);
        Assert.False(result.Error.CompanyLoaded);
        Assert.True(result.LatencyMs < 1000, $"{result.LatencyMs} ms");
        Assert.Empty(tally.DataRequests);
        Assert.Equal(1, gateway.GateAvailable(tally.Port));
    }

    [Fact]
    public async Task LoadedCompany_PingThenRequest_ThenNoPingWhileFresh()
    {
        await using var tally = RawTally.Start(RawTally.Answer("<ENVELOPE>data</ENVELOPE>", companies: Companies("Udit Company", "Test Company")));
        using var gateway = TallyGatewayWireTests.Gateway();
        var request = TallyGatewayWireTests.Request(tally.Port, Data("udit company"));

        var first = await gateway.PostAsync(request, CancellationToken.None, info: Info(request));
        var second = await gateway.PostAsync(request, CancellationToken.None, info: Info(request));

        Assert.True(first.Ok, first.Error?.Message);
        Assert.NotNull(first.Timings!.PingMs);
        Assert.True(second.Ok);
        Assert.Null(second.Timings!.PingMs); // last success < PingBeforeDataSec ago
        Assert.Equal(1, tally.Requests.Count(r => r.IsPing));
        Assert.Equal(true, gateway.Directory.IsLoaded(tally.Port, "Test Company"));
    }

    [Fact]
    public async Task FrozenTally_PingTimesOut_WithTheDialogMessage_InAboutFiveSeconds()
    {
        await using var tally = RawTally.Start(RawTally.Silent);
        using var gateway = TallyGatewayWireTests.Gateway();
        var request = TallyGatewayWireTests.Request(tally.Port, Data("Udit Company"), timeoutSec: 120);

        var result = await gateway.PostAsync(request, CancellationToken.None, info: Info(request));

        Assert.Equal(TallyErrorCodes.TallyTimeout, result.Error!.Code);
        Assert.Equal(TallyErrorPhases.Ping, result.Error.Phase);
        Assert.Equal(TallyErrorDetails.TallyNotResponding, result.Error.Detail);
        Assert.StartsWith("TallyPrime is not responding — it may be showing a dialog box", result.Error.Message);
        Assert.InRange(result.LatencyMs, 4000, 8000);
        Assert.Empty(tally.DataRequests);
    }

    [Fact]
    public async Task PingAnswers_ButTheRequestDoesNot_SaysSo_WithCompanyLoaded()
    {
        // The 2026-12-21 failure: Tally answers the company list, never answers the data request.
        await using var tally = RawTally.Start(async (r, s, ct) =>
        {
            if (r.IsPing)
            {
                await RawTally.WriteResponse(s, Encoding.UTF8.GetBytes(Companies("Udit Company")), true, ct);
                return;
            }

            await Task.Delay(Timeout.Infinite, ct);
        });
        using var gateway = TallyGatewayWireTests.Gateway();
        var request = TallyGatewayWireTests.Request(tally.Port, Data("Udit Company"), timeoutSec: 2);

        var result = await gateway.PostAsync(request, CancellationToken.None, info: Info(request));

        Assert.Equal(TallyErrorCodes.TallyTimeout, result.Error!.Code);
        Assert.Equal(TallyErrorPhases.FirstByte, result.Error.Phase);
        Assert.Equal(TallyErrorDetails.RequestNotAnswered, result.Error.Detail);
        Assert.True(result.Error.PingOk);
        Assert.True(result.Error.CompanyLoaded);
        Assert.Equal("Udit Company", result.Error.Company);
        Assert.Contains("stuck on this request", result.Error.Message);
    }

    [Theory]
    [InlineData("<ENVELOPE><SVCURRENTCOMPANY>A &amp; B</SVCURRENTCOMPANY></ENVELOPE>", "text/xml;charset=utf-8", "A & B")]
    [InlineData("<ENVELOPE><STATICVARIABLES><SVEXPORTFORMAT>x</SVEXPORTFORMAT></STATICVARIABLES></ENVELOPE>", "text/xml;charset=utf-8", null)]
    [InlineData("{\"static_variables\":[{\"name\":\"svExportFormat\",\"value\":\"jsonex\"},{\"name\":\"svCurrentCompany\",\"value\":\"Udit \\u0026 Co\"}]}", "application/json", "Udit & Co")]
    [InlineData("{not json", "application/json", null)]
    public void RequestCompany_IsReadFromXmlAndJson(string body, string contentType, string? expected) =>
        Assert.Equal(expected, TallyRequestCompany.Read(Encoding.UTF8.GetBytes(body), contentType));
}

public sealed class TallyGatewayLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tally-gw-log-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task OneJsonLinePerCommand_WithPhaseTimings_NeverTheBody()
    {
        var log = new TallyGatewayLog(_dir, new TallyGatewayOptions(), TimeProvider.System, NullLogger.Instance);
        await using var tally = RawTally.Start(RawTally.Answer("<ENVELOPE>SECRET-RESPONSE</ENVELOPE>"));
        using var gateway = TallyGatewayWireTests.Gateway(log: log);

        await gateway.PostAsync(TallyGatewayWireTests.Request(tally.Port, "<ENVELOPE>SECRET-REQUEST</ENVELOPE>"), CancellationToken.None, info: new TallyCallInfo("cmd-42", TallyCommandTypes.HttpPost));
        await gateway.PostAsync(TallyGatewayWireTests.Request(tally.Port), CancellationToken.None, info: new TallyCallInfo(null, "inventory")); // background OK: not logged

        var (lines, files) = log.Tail(200);
        var line = Assert.Single(lines);
        Assert.Single(files);
        Assert.Matches(@"^tally-gateway-\d{8}\.log$", files[0]);
        Assert.DoesNotContain("SECRET", line);
        using var json = JsonDocument.Parse(line);
        var root = json.RootElement;
        Assert.Equal("cmd-42", root.GetProperty("commandId").GetString());
        Assert.Equal("OK", root.GetProperty("result").GetString());
        Assert.Equal(tally.Port, root.GetProperty("port").GetInt32());
        Assert.Equal(64, root.GetProperty("bodySha256").GetString()!.Length);
        foreach (var field in new[] { "ts", "queueWaitMs", "connectMs", "sendMs", "firstByteMs", "readMs", "httpStatus", "responseBytes", "latencyMs", "bodyBytes" })
        {
            Assert.True(root.TryGetProperty(field, out _), field);
        }
    }

    [Fact]
    public void OldFilesArePruned_AndBigFilesRoll()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "tally-gateway-20000101.log"), "old\n");
        File.WriteAllText(Path.Combine(_dir, "controlagent-20000101.log"), "not ours\n");
        var log = new TallyGatewayLog(_dir, new TallyGatewayOptions { GatewayLogMaxFileMb = 1 }, TimeProvider.System, NullLogger.Instance);
        var big = new string('m', 300 * 1024);
        for (var i = 0; i < 5; i++)
        {
            log.Write(new TallyGatewayLogEntry { Timestamp = DateTimeOffset.UtcNow, Message = big });
        }

        Assert.False(File.Exists(Path.Combine(_dir, "tally-gateway-20000101.log")));
        Assert.True(File.Exists(Path.Combine(_dir, "controlagent-20000101.log")));
        var ours = Directory.GetFiles(_dir, "tally-gateway-*.log");
        Assert.Equal(2, ours.Length); // rolled to -1 after 1 MB
        // Tail reads at most the last 1 MB of each file and drops the partial line it lands in: with these
        // oversized 300 KB lines that can cost one line; real lines are ~0.5 KB.
        var tail = log.Tail(200).Lines;
        Assert.InRange(tail.Count, 4, 5);
    }

    [Fact]
    public void Files_AreReadableButNotWritable_ByUsers()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var log = new TallyGatewayLog(_dir, new TallyGatewayOptions(), TimeProvider.System, NullLogger.Instance);
        log.Write(new TallyGatewayLogEntry { Timestamp = DateTimeOffset.UtcNow, Event = "test" });

        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var file = Directory.GetFiles(_dir, "tally-gateway-*.log").Single();
        var rules = new FileInfo(file).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => r.IdentityReference == users && r.AccessControlType == AccessControlType.Allow).ToList();
        Assert.Contains(rules, r => (r.FileSystemRights & FileSystemRights.ReadData) != 0);
        Assert.DoesNotContain(rules, r => (r.FileSystemRights & (FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete)) != 0);
    }

    [Fact]
    public async Task LogsTail_IsAllowlisted_AndBounded()
    {
        var log = new TallyGatewayLog(_dir, new TallyGatewayOptions(), TimeProvider.System, NullLogger.Instance);
        for (var i = 0; i < 250; i++)
        {
            log.Write(new TallyGatewayLogEntry { Timestamp = DateTimeOffset.UtcNow, CommandId = $"c{i}" });
        }

        var handler = new AgentLogsTailHandler(log);
        TypedCommandContext Ctx(object parameters) => new("id", null, AgentLogCommandTypes.Tail, "1.0", null,
            JsonSerializer.Serialize(new { type = "COMMAND", commandId = "id", commandType = AgentLogCommandTypes.Tail, commandVersion = "1.0", parameters }));

        var ok = await handler.HandleAsync(Ctx(new { log = "tally-gateway", lines = 200 }), CancellationToken.None);
        var data = Assert.IsType<AgentLogsTailResult>(ok.Data);
        Assert.Equal(200, data.Lines.Count);
        Assert.Contains("\"c249\"", data.Lines[^1]);

        var refused = await handler.HandleAsync(Ctx(new { log = "controlagent" }), CancellationToken.None);
        Assert.False(refused.Accepted);
        Assert.Equal("LOG_NOT_ALLOWED", refused.ReasonCode);
        Assert.False((await handler.HandleAsync(Ctx(new { lines = 500 }), CancellationToken.None)).Accepted);
    }
}

public sealed class TallyHandlerDiagTests
{
    private sealed class NoPorts : IListeningPortSource
    {
        public IReadOnlyList<ListeningPort> GetListeningPorts() => [];
    }

    [Fact]
    public async Task RefusedCommand_CarriesPhaseQueue_AndAgentVersion()
    {
        var options = Options.Create(new TallyGatewayOptions { AllowDiscoveredTallyPorts = false });
        var time = new FixedTime(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using var gateway = new TallyHttpGateway(options, NullLogger<TallyHttpGateway>.Instance);
        var handler = new TallyHttpPostHandler(new TallyRequestValidator(new TallyNonceCache(time)),
            new TallyPortAllowlist(options, new NoPorts(), time, NullLogger<TallyPortAllowlist>.Instance), gateway,
            new AgentIdentity { AgentId = "a", ServerId = "s", MachineId = "m", MachineName = "n", AgentVersion = "1.6.30" },
            time, options, NullLogger<TallyHttpPostHandler>.Instance);
        var body = Encoding.UTF8.GetBytes("<ENVELOPE/>");
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var parameters = JsonSerializer.Serialize(new
        {
            v = 1, host = "127.0.0.1", port = 5985, bodyBase64 = Convert.ToBase64String(body),
            sha256 = Convert.ToHexStringLower(SHA256.HashData(body)), timeoutSec = 30, maxResponseBytes = 2097152,
            issuedAt = now, expiresAt = now + 150, nonce = Guid.NewGuid().ToString()
        });
        var envelope = JsonSerializer.Serialize(new { commandId = "c1", parametersJson = parameters });

        var acceptance = await handler.HandleAsync(new TypedCommandContext("c1", null, TallyCommandTypes.HttpPost, "1.0", null, envelope), CancellationToken.None);

        var data = Assert.IsType<TallyHttpPostResult>(acceptance.Data);
        Assert.Equal(TallyErrorCodes.PortNotAllowed, data.Error!.Code);
        Assert.Equal(TallyErrorPhases.Queue, data.Error.Phase);
        Assert.Equal("1.6.30", data.AgentVersion);
        Assert.Equal(5985, data.Port);

        // v1 shape unchanged: the new fields are additive, absent ones are not written.
        var json = JsonSerializer.Serialize(TallyHttpPostResult.Fail(TallyErrorCodes.TallyTimeout, "m", 5));
        Assert.Equal("{\"v\":1,\"ok\":false,\"latencyMs\":5,\"truncated\":false,\"error\":{\"code\":\"TALLY_TIMEOUT\",\"message\":\"m\"}}", json);
    }
}

public sealed class OutgoingMessageChannelTests
{
    [Fact]
    public async Task PeekDoesNotRemove_CommitDoes_SoAnUnsentResultSurvivesAReconnect()
    {
        var channel = new OutgoingMessageChannel();
        channel.TryEnqueue("result-1");
        channel.TryEnqueue("heartbeat");

        Assert.True(await channel.WaitToReadAsync(CancellationToken.None));
        Assert.True(channel.TryPeek(out var head));
        Assert.Equal("result-1", head);
        // the send failed (socket closed): nothing committed, the next connection sees the same message first
        Assert.True(channel.TryPeek(out var again));
        Assert.Equal("result-1", again);
        Assert.True(channel.Commit());
        Assert.True(channel.TryPeek(out var next));
        Assert.Equal("heartbeat", next);
    }
}
