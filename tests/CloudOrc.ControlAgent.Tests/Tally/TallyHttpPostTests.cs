using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Identity;
using CloudOrc.Agent.Contracts.Tally;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Tally;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tests.Tally;

/// <summary>Validation rules of AGENT_TYPED_COMMAND_SPEC.md §3 (the .NET twin of validateTallyHttpPostParameters).</summary>
public sealed class TallyRequestValidatorTests
{
    // Vectors produced by the backend builder (buildTallyHttpPostCommand) with this key, serverId and clock.
    private const string HexKey = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
    private const long Now = 1800000000;

    private const string BackendXmlVector =
        """{"v":1,"host":"127.0.0.1","port":9000,"bodyBase64":"PEVOVkVMT1BFPjxIRUFERVI+PFRBTExZUkVRVUVTVD5FeHBvcnQ8L1RBTExZUkVRVUVTVD48L0hFQURFUj48L0VOVkVMT1BFPg==","sha256":"7ecda56d2de1674dc0a14301711cccb8dc18c17370e134178729c0165d49c155","timeoutSec":60,"maxResponseBytes":2097152,"issuedAt":1800000000,"expiresAt":1800000180,"nonce":"6a31eaa9-d7d2-483d-91e6-81fda26672d4","signature":"g1XDxI8G9zm4VuwwahJtj5NErLaVJoV46BWlW5NwHPI"}""";

    private const string BackendJsonVector =
        """{"v":1,"host":"127.0.0.1","port":9001,"bodyBase64":"eyJzdGF0aWMiOjF9","sha256":"56de4b502ffcc25f117803026db41aeb6ec611558c169ea1fda0c08813a55f14","timeoutSec":30,"maxResponseBytes":2097152,"issuedAt":1800000000,"expiresAt":1800000150,"nonce":"fdf47fb5-ca42-46e4-94e4-974c9e793d54","contentType":"application/json","headers":{"version":"1","tallyrequest":"Export","type":"Collection","id":"Ledgers"},"signature":"Ocdehl_tKIsC2PanvGOBM7RMAMnoGCH8LjNfLyHbjzQ"}""";

    private static TallyRequestValidator NewValidator() => new(new TallyNonceCache(new FixedTime(Now)));

    private static TallyValidationContext Ctx(string commandId = "cmd-1", byte[]? key = null, Func<int, bool>? ports = null, bool allowUnsigned = false) =>
        new("srv-42", commandId, Now, ports ?? (p => p is 9000 or 9001), key, allowUnsigned);

    private static TallyValidation Run(TallyRequestValidator validator, string json, TallyValidationContext ctx)
    {
        using var doc = JsonDocument.Parse(json);
        return validator.Validate(doc.RootElement, ctx);
    }

    private static string Valid(Action<Dictionary<string, object?>>? change = null)
    {
        var body = Encoding.UTF8.GetBytes("<ENVELOPE/>");
        var p = new Dictionary<string, object?>
        {
            ["v"] = 1,
            ["host"] = "127.0.0.1",
            ["port"] = 9000,
            ["bodyBase64"] = Convert.ToBase64String(body),
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(body)),
            ["timeoutSec"] = 60,
            ["maxResponseBytes"] = 2097152,
            ["issuedAt"] = Now,
            ["expiresAt"] = Now + 180,
            ["nonce"] = Guid.NewGuid().ToString()
        };
        change?.Invoke(p);
        return JsonSerializer.Serialize(p);
    }

    [Fact]
    public void BackendSignedXmlVector_IsAccepted()
    {
        var result = Run(NewValidator(), BackendXmlVector, Ctx("cmd-1", TallyRequestValidator.ParseKey(HexKey)));

        Assert.True(result.Ok, result.Code);
        Assert.Equal(9000, result.Request!.Port);
        Assert.Equal(TallyContentTypes.Xml, result.Request.ContentType);
        Assert.Empty(result.Request.Headers);
    }

    [Fact]
    public void BackendSignedJsonVector_WithHeaders_IsAccepted()
    {
        var result = Run(NewValidator(), BackendJsonVector, Ctx("cmd-2", TallyRequestValidator.ParseKey(HexKey)));

        Assert.True(result.Ok, result.Code);
        Assert.Equal("application/json", result.Request!.ContentType);
        Assert.Equal(["version", "tallyrequest", "type", "id"], result.Request.Headers.Select(h => h.Key));
    }

    [Fact]
    public void Signature_IsBoundToCommandIdAndServer()
    {
        var key = TallyRequestValidator.ParseKey(HexKey);

        Assert.Equal(TallyErrorCodes.SignatureInvalid, Run(NewValidator(), BackendXmlVector, Ctx("cmd-OTHER", key)).Code);
        Assert.Equal(TallyErrorCodes.SignatureInvalid, Run(NewValidator(), BackendXmlVector,
            new TallyValidationContext("srv-OTHER", "cmd-1", Now, _ => true, key, false)).Code);
    }

    [Fact]
    public void KeyConfigured_UnsignedRefused_UnlessRolloutFlag()
    {
        var key = TallyRequestValidator.ParseKey(HexKey);

        Assert.Equal(TallyErrorCodes.SignatureInvalid, Run(NewValidator(), Valid(), Ctx(key: key)).Code);
        Assert.True(Run(NewValidator(), Valid(), Ctx(key: key, allowUnsigned: true)).Ok);
    }

    [Fact]
    public void NoKey_UnsignedAccepted()
    {
        Assert.True(Run(NewValidator(), Valid(), Ctx()).Ok);
    }

    [Theory]
    [InlineData("unknownField", TallyErrorCodes.InvalidParameters)]
    [InlineData("v2", TallyErrorCodes.InvalidParameters)]
    [InlineData("localhost", TallyErrorCodes.HostNotAllowed)]
    [InlineData("ipv6", TallyErrorCodes.HostNotAllowed)]
    [InlineData("winrmPort", TallyErrorCodes.PortNotAllowed)]
    [InlineData("lowPort", TallyErrorCodes.PortNotAllowed)]
    [InlineData("badBase64", TallyErrorCodes.InvalidParameters)]
    [InlineData("emptyBody", TallyErrorCodes.BodyTooLarge)]
    [InlineData("bigBody", TallyErrorCodes.BodyTooLarge)]
    [InlineData("wrongSha", TallyErrorCodes.Sha256Mismatch)]
    [InlineData("upperSha", TallyErrorCodes.Sha256Mismatch)]
    [InlineData("timeoutTooLong", TallyErrorCodes.InvalidParameters)]
    [InlineData("responseCapTooBig", TallyErrorCodes.InvalidParameters)]
    [InlineData("expired", TallyErrorCodes.Expired)]
    [InlineData("future", TallyErrorCodes.Expired)]
    [InlineData("badNonce", TallyErrorCodes.InvalidParameters)]
    [InlineData("badContentType", TallyErrorCodes.InvalidParameters)]
    [InlineData("badHeader", TallyErrorCodes.InvalidParameters)]
    [InlineData("headerInjection", TallyErrorCodes.InvalidParameters)]
    public void Refusals(string mutation, string expectedCode)
    {
        var json = Valid(p =>
        {
            switch (mutation)
            {
                case "unknownField": p["script"] = "Remove-Item C:\\"; break;
                case "v2": p["v"] = 2; break;
                case "localhost": p["host"] = "localhost"; break;
                case "ipv6": p["host"] = "::1"; break;
                case "winrmPort": p["port"] = 5985; break;
                case "lowPort": p["port"] = 22; break;
                case "badBase64": p["bodyBase64"] = "not base64!"; break;
                case "emptyBody": p["bodyBase64"] = ""; p["sha256"] = Convert.ToHexStringLower(SHA256.HashData([])); break;
                case "bigBody":
                    var big = new byte[TallyLimits.MaxRequestBytes + 1];
                    p["bodyBase64"] = Convert.ToBase64String(big);
                    p["sha256"] = Convert.ToHexStringLower(SHA256.HashData(big));
                    break;
                case "wrongSha": p["sha256"] = new string('a', 64); break;
                case "upperSha": p["sha256"] = ((string)p["sha256"]!).ToUpperInvariant(); break;
                case "timeoutTooLong": p["timeoutSec"] = 301; break;
                case "responseCapTooBig": p["maxResponseBytes"] = TallyLimits.MaxResponseBytes + 1; break;
                case "expired": p["issuedAt"] = Now - 400; p["expiresAt"] = Now - 1; break;
                case "future": p["issuedAt"] = Now + 120; p["expiresAt"] = Now + 300; break;
                case "badNonce": p["nonce"] = "abc"; break;
                case "badContentType": p["contentType"] = "text/html"; break;
                case "badHeader": p["headers"] = new Dictionary<string, string> { ["x-evil"] = "1" }; break;
                case "headerInjection": p["headers"] = new Dictionary<string, string> { ["id"] = "Ledgers\r\nX: y" }; break;
            }
        });

        var result = Run(NewValidator(), json, Ctx(ports: p => p is 9000 or 5985 or 22 ? p == 9000 : false));

        Assert.False(result.Ok);
        Assert.Equal(expectedCode, result.Code);
    }

    [Fact]
    public void SameNonceTwice_IsReplayed()
    {
        var validator = NewValidator();
        var json = Valid();

        Assert.True(Run(validator, json, Ctx("a")).Ok);
        Assert.Equal(TallyErrorCodes.Replayed, Run(validator, json, Ctx("b")).Code);
    }

    [Fact]
    public void RefusedSignature_DoesNotBurnTheNonce()
    {
        var validator = NewValidator();
        var key = TallyRequestValidator.ParseKey(HexKey);

        Assert.Equal(TallyErrorCodes.SignatureInvalid, Run(validator, BackendXmlVector, Ctx("forged", key)).Code);
        Assert.True(Run(validator, BackendXmlVector, Ctx("cmd-1", key)).Ok);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("tooshort", false)]
    [InlineData(HexKey, true)]
    [InlineData("ABEiM0RVZneImaq7zN3u/wARIjNEVWZ3iJmqu8zd7v8=", true)]
    public void ParseKey(string? raw, bool usable) => Assert.Equal(usable, TallyRequestValidator.ParseKey(raw) is not null);
}

public sealed class TallyPortAllowlistTests
{
    private sealed class FakePorts(params ListeningPort[] ports) : IListeningPortSource
    {
        public int Reads { get; private set; }

        public IReadOnlyList<ListeningPort> GetListeningPorts()
        {
            Reads++;
            return ports;
        }
    }

    private static TallyPortAllowlist Allowlist(IListeningPortSource source, TallyGatewayOptions? options = null, TimeProvider? time = null) =>
        new(Options.Create(options ?? new TallyGatewayOptions()), source, time ?? new FixedTime(1000), NullLogger<TallyPortAllowlist>.Instance);

    [Fact]
    public void PortOwnedByTally_IsAllowed_OtherServicesAreNot()
    {
        var list = Allowlist(new FakePorts(
            new ListeningPort(9000, 10, "tally"),
            new ListeningPort(9005, 11, "TallyPrime"),
            new ListeningPort(5985, 4, "System"),
            new ListeningPort(3389, 12, "svchost")));

        Assert.True(list.IsAllowed(9000));
        Assert.True(list.IsAllowed(9005));
        Assert.False(list.IsAllowed(5985));
        Assert.False(list.IsAllowed(3389));
        Assert.False(list.IsAllowed(22));
    }

    [Fact]
    public void ConfiguredPort_IsAllowed_EvenWhenDiscoveryIsOff()
    {
        var list = Allowlist(new FakePorts(), new TallyGatewayOptions { AllowedPorts = [9100], AllowDiscoveredTallyPorts = false });

        Assert.True(list.IsAllowed(9100));
        Assert.False(list.IsAllowed(9000));
    }

    [Fact]
    public void DiscoveredPorts_AreCached()
    {
        var source = new FakePorts(new ListeningPort(9000, 10, "tally"));
        var list = Allowlist(source);

        for (var i = 0; i < 20; i++)
        {
            Assert.True(list.IsAllowed(9000));
        }

        Assert.Equal(1, source.Reads);
    }

    [Fact]
    public void BrokenTcpTable_FailsClosed()
    {
        var list = Allowlist(new ThrowingPorts(), new TallyGatewayOptions { AllowedPorts = [9100] });

        Assert.False(list.IsAllowed(9000));
        Assert.True(list.IsAllowed(9100));
    }

    private sealed class ThrowingPorts : IListeningPortSource
    {
        public IReadOnlyList<ListeningPort> GetListeningPorts() => throw new InvalidOperationException("boom");
    }

    [Fact]
    public void RealTcpTable_CanBeRead()
    {
        // Smoke test of the P/Invoke on this machine: must not throw; our own listener must show up.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var ports = new WindowsListeningPortSource().GetListeningPorts();

        Assert.Contains(ports, p => p.Port == port && p.ProcessId == Environment.ProcessId);
    }
}

public sealed class TallyHttpGatewayTests
{
    private static TallyHttpGateway Gateway(TallyGatewayOptions? options = null) =>
        new(Options.Create(options ?? new TallyGatewayOptions { ConnectTimeoutSeconds = 2 }), NullLogger<TallyHttpGateway>.Instance);

    private static ValidatedTallyRequest Request(int port, string body = "<ENVELOPE/>", int timeoutSec = 10, int maxResponse = TallyLimits.MaxResponseBytes) =>
        new(port, Encoding.UTF8.GetBytes(body), timeoutSec, maxResponse, TallyContentTypes.Xml, [], Guid.NewGuid().ToString(), 0);

    [Fact]
    public async Task Post_ReturnsBodyStatusAndHash_AndSendsExactBytes()
    {
        await using var tally = FakeTally.Start(req => FakeTally.Ok("<RESPONSE>" + req.Body + "</RESPONSE>"));
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port, "<ENVELOPE>Export</ENVELOPE>"), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.Equal(200, result.HttpStatus);
        var body = Convert.FromBase64String(result.BodyBase64!);
        Assert.Equal("<RESPONSE><ENVELOPE>Export</ENVELOPE></RESPONSE>", Encoding.UTF8.GetString(body));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(body)), result.BodySha256);
        Assert.False(result.Truncated);
        Assert.Equal("text/xml;charset=utf-8", tally.LastContentType);
    }

    [Fact]
    public async Task LargeResponse_IsTruncatedAtTheCap()
    {
        await using var tally = FakeTally.Start(_ => FakeTally.Ok(new string('x', 10_000)));
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port, maxResponse: 1000), CancellationToken.None);

        Assert.True(result.Ok);
        Assert.True(result.Truncated);
        Assert.Equal(1000, Convert.FromBase64String(result.BodyBase64!).Length);
    }

    /// <summary>A connect that never completes (Windows retrying the SYN to a closed port): the transport's own timer fires.</summary>
    private sealed class ConnectTimeoutTransport : ITallyTransport
    {
        public Task<TallyWireResponse> SendAsync(TallyWireRequest request, TallyCallProgress progress, TimeSpan connectTimeout, CancellationToken cancellationToken) =>
            Task.FromException<TallyWireResponse>(new TallyWireException(TallyErrorPhases.Connect, $"Could not connect to Tally on 127.0.0.1:{request.Port} within 5s"));
    }

    [Fact]
    public async Task ConnectTimeout_IsUnreachable_NotAnUncertainTimeout()
    {
        using var gateway = new TallyHttpGateway(Options.Create(new TallyGatewayOptions()), NullLogger<TallyHttpGateway>.Instance, new ConnectTimeoutTransport());

        var result = await gateway.PostAsync(Request(9000), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(TallyErrorCodes.TallyUnreachable, result.Error!.Code);
        Assert.Equal(TallyErrorPhases.Connect, result.Error.Phase);
        Assert.StartsWith("Could not connect", result.Error.Message);
    }

    [Fact]
    public async Task ClosedPort_IsUnreachable_Fast()
    {
        var port = FakeTally.FreePort();
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(port), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(TallyErrorCodes.TallyUnreachable, result.Error!.Code);
        Assert.True(result.LatencyMs < 5000);
    }

    [Fact]
    public async Task SilentTally_TimesOut()
    {
        await using var tally = FakeTally.Start(_ => FakeTally.Hang);
        using var gateway = Gateway();

        var result = await gateway.PostAsync(Request(tally.Port, timeoutSec: 5), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(TallyErrorCodes.TallyTimeout, result.Error!.Code);
    }

    [Fact]
    public async Task SamePort_IsCalledOneAtATime_DifferentPortsInParallel()
    {
        await using var a = FakeTally.Start(_ => FakeTally.Ok("a", delayMs: 300));
        await using var b = FakeTally.Start(_ => FakeTally.Ok("b", delayMs: 300));
        using var gateway = Gateway();

        await Task.WhenAll(
            gateway.PostAsync(Request(a.Port), CancellationToken.None),
            gateway.PostAsync(Request(a.Port), CancellationToken.None),
            gateway.PostAsync(Request(a.Port), CancellationToken.None),
            gateway.PostAsync(Request(b.Port), CancellationToken.None),
            gateway.PostAsync(Request(b.Port), CancellationToken.None));

        Assert.Equal(1, a.MaxConcurrent);
        Assert.Equal(1, b.MaxConcurrent);
        Assert.Equal(3, a.Requests);
    }

    [Fact]
    public async Task BusyPort_ReportsBusy_WithoutSending()
    {
        await using var tally = FakeTally.Start(_ => FakeTally.Ok("slow", delayMs: 4000));
        using var gateway = Gateway(new TallyGatewayOptions { ConnectTimeoutSeconds = 2, QueueWaitMaxSec = 1 });

        var first = gateway.PostAsync(Request(tally.Port, timeoutSec: 30), CancellationToken.None, info: new TallyCallInfo("cmd-first"));
        await Task.Delay(200);
        var second = await gateway.PostAsync(Request(tally.Port, timeoutSec: 5), CancellationToken.None);

        Assert.Equal(TallyErrorCodes.Busy, second.Error!.Code);
        Assert.Equal(TallyErrorPhases.Queue, second.Error.Phase);
        Assert.Contains("command cmd-first", second.Error.Message);
        Assert.Contains($"port {tally.Port}", second.Error.Message);
        Assert.InRange(second.QueueWaitMs!.Value, 800, 3000);
        Assert.True((await first).Ok);
        Assert.Equal(1, tally.Requests);
    }
}

public sealed class TallyHttpPostHandlerTests
{
    [Fact]
    public async Task Handler_EndToEnd_ValidatesCallsTallyAndReturnsTypedData()
    {
        await using var tally = FakeTally.Start(_ => FakeTally.Ok("<ENVELOPE><COMPANY>Acme</COMPANY></ENVELOPE>"));
        var options = Options.Create(new TallyGatewayOptions { AllowedPorts = [tally.Port], AllowDiscoveredTallyPorts = false });
        using var gateway = new TallyHttpGateway(options, NullLogger<TallyHttpGateway>.Instance);
        var time = new FixedTime(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var handler = new TallyHttpPostHandler(
            new TallyRequestValidator(new TallyNonceCache(time)),
            new TallyPortAllowlist(options, new NoPorts(), time, NullLogger<TallyPortAllowlist>.Instance),
            gateway,
            new AgentIdentity { AgentId = "a", ServerId = "srv", MachineId = "m", MachineName = "n", AgentVersion = "1" },
            time,
            options,
            NullLogger<TallyHttpPostHandler>.Instance);

        var body = Encoding.UTF8.GetBytes("<ENVELOPE/>");
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var parameters = JsonSerializer.Serialize(new
        {
            v = 1, host = "127.0.0.1", port = tally.Port, bodyBase64 = Convert.ToBase64String(body),
            sha256 = Convert.ToHexStringLower(SHA256.HashData(body)), timeoutSec = 30, maxResponseBytes = 2097152,
            issuedAt = now, expiresAt = now + 150, nonce = Guid.NewGuid().ToString()
        });
        // Same envelope shape the backend sends: signed text in parametersJson.
        var envelope = JsonSerializer.Serialize(new { type = "COMMAND", commandId = "c1", commandType = TallyCommandTypes.HttpPost, commandVersion = "1.0", parametersJson = parameters });

        var acceptance = await handler.HandleAsync(new TypedCommandContext("c1", "c1", TallyCommandTypes.HttpPost, "1.0", "system", envelope), CancellationToken.None);

        Assert.True(acceptance.Accepted);
        var data = Assert.IsType<TallyHttpPostResult>(acceptance.Data);
        Assert.Equal("<ENVELOPE><COMPANY>Acme</COMPANY></ENVELOPE>", Encoding.UTF8.GetString(Convert.FromBase64String(data.BodyBase64!)));

        // A port nobody allowed is refused before any network call.
        var refused = await handler.HandleAsync(new TypedCommandContext("c2", "c2", TallyCommandTypes.HttpPost, "1.0", "system",
            envelope.Replace($"\\u0022port\\u0022:{tally.Port}", "\\u0022port\\u0022:5985").Replace($"\"port\":{tally.Port}", "\"port\":5985")), CancellationToken.None);
        Assert.False(refused.Accepted);
        Assert.Equal(TallyErrorCodes.PortNotAllowed, refused.ReasonCode);
        Assert.Equal(1, tally.Requests);
    }

    [Fact]
    public void LargeResult_IsCompactedForTheInbox_SmallIsKept()
    {
        var options = Options.Create(new TallyGatewayOptions { InboxBodyRetainBytes = 100 });
        var time = new FixedTime(1);
        using var gateway = new TallyHttpGateway(options, NullLogger<TallyHttpGateway>.Instance);
        var handler = new TallyHttpPostHandler(new TallyRequestValidator(new TallyNonceCache(time)),
            new TallyPortAllowlist(options, new NoPorts(), time, NullLogger<TallyPortAllowlist>.Instance), gateway,
            new AgentIdentity { AgentId = "a", ServerId = "s", MachineId = "m", MachineName = "n", AgentVersion = "1" },
            time, options, NullLogger<TallyHttpPostHandler>.Instance);

        var small = new TypedCommandAcceptance { Accepted = true, Data = new TallyHttpPostResult { Ok = true, HttpStatus = 200, BodyBase64 = Convert.ToBase64String(new byte[50]) } };
        var large = new TypedCommandAcceptance { Accepted = true, Data = new TallyHttpPostResult { Ok = true, HttpStatus = 200, BodyBase64 = Convert.ToBase64String(new byte[5000]) } };

        Assert.Same(small, handler.CompactForInbox(small));
        var compact = handler.CompactForInbox(large);
        Assert.False(compact.Accepted);
        Assert.Equal(TallyErrorCodes.AgentError, compact.ReasonCode);
        Assert.Null(((TallyHttpPostResult)compact.Data!).BodyBase64);
    }

    private sealed class NoPorts : IListeningPortSource
    {
        public IReadOnlyList<ListeningPort> GetListeningPorts() => [];
    }
}

internal sealed class FixedTime(long unixSeconds) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
}

/// <summary>Minimal HTTP/1.1 server standing in for Tally's XML port (one request per connection or keep-alive).</summary>
internal sealed class FakeTally : IAsyncDisposable
{
    public sealed record Req(string Body, string? ContentType);

    public sealed record Resp(string? Body, int DelayMs, bool HangForever);

    public static readonly Resp Hang = new(null, 0, true);

    public static Resp Ok(string body, int delayMs = 0) => new(body, delayMs, false);

    private readonly TcpListener _listener;
    private readonly Func<Req, Resp> _reply;
    private readonly CancellationTokenSource _stop = new();
    private int _active;
    private int _maxConcurrent;
    private int _requests;

    private FakeTally(Func<Req, Resp> reply)
    {
        _reply = reply;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    public static FakeTally Start(Func<Req, Resp> reply) => new(reply);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

    public int Requests => Volatile.Read(ref _requests);

    public string? LastContentType { get; private set; }

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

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
            while (!_stop.IsCancellationRequested)
            {
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    int n;
                    try
                    {
                        n = await stream.ReadAsync(one, _stop.Token);
                    }
                    catch
                    {
                        return;
                    }

                    if (n == 0)
                    {
                        return;
                    }

                    head.Append((char)one[0]);
                }

                var lines = head.ToString().Split("\r\n");
                var length = lines.Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Select(l => int.Parse(l[15..].Trim())).FirstOrDefault();
                LastContentType = lines.Where(l => l.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase)).Select(l => l[13..].Trim()).FirstOrDefault();
                var body = new byte[length];
                var read = 0;
                while (read < length)
                {
                    read += await stream.ReadAsync(body.AsMemory(read), _stop.Token);
                }

                Interlocked.Increment(ref _requests);
                var now = Interlocked.Increment(ref _active);
                int seen;
                do
                {
                    seen = _maxConcurrent;
                }
                while (now > seen && Interlocked.CompareExchange(ref _maxConcurrent, now, seen) != seen);

                var resp = _reply(new Req(Encoding.UTF8.GetString(body), LastContentType));
                try
                {
                    if (resp.HangForever)
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                    }

                    if (resp.DelayMs > 0)
                    {
                        await Task.Delay(resp.DelayMs, _stop.Token);
                    }

                    var payload = Encoding.UTF8.GetBytes(resp.Body ?? "");
                    var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/xml; charset=utf-8\r\nContent-Length: {payload.Length}\r\n\r\n");
                    await stream.WriteAsync(header, _stop.Token);
                    await stream.WriteAsync(payload, _stop.Token);
                }
                catch
                {
                    return;
                }
                finally
                {
                    Interlocked.Decrement(ref _active);
                }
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
