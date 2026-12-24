using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Identity;
using CloudOrc.Agent.Contracts.Tally;
using CloudOrc.ControlAgent.Backend;
using CloudOrc.ControlAgent.Tally;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tests.Tally;

internal sealed class MutableTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class FakeLoad(double? cpu) : ITallyLoadSignal
{
    public double? Cpu { get; set; } = cpu;

    public double? CpuPercent => Cpu;
}

public sealed class TallyCompanyListParserTests
{
    internal static string CompanyList(params (string Name, string Guid, long Mst, long Vch)[] companies)
    {
        var sb = new StringBuilder("<ENVELOPE><BODY><DATA><COLLECTION>");
        foreach (var c in companies)
        {
            sb.Append($"<COMPANY NAME=\"{c.Name}\" RESERVEDNAME=\"\"><NAME TYPE=\"String\">{c.Name}</NAME>")
                .Append($"<GUID TYPE=\"String\">{c.Guid}</GUID><STARTINGFROM TYPE=\"Date\">20240401</STARTINGFROM>")
                .Append($"<BOOKSFROM TYPE=\"Date\">20240401</BOOKSFROM><ALTMSTID TYPE=\"Number\"> {c.Mst}</ALTMSTID>")
                .Append($"<ALTVCHID TYPE=\"Number\"> {c.Vch}</ALTVCHID></COMPANY>");
        }

        return sb.Append("</COLLECTION></DATA></BODY></ENVELOPE>").ToString();
    }

    [Fact]
    public void Parses_NamesGuidsAndAlterIds_LikeTheBackendParser()
    {
        var xml = CompanyList(("Acme &amp; Sons", "g-1", 120, 4500), ("Beta Traders", "g-2", 7, 0));

        var result = TallyCompanyListParser.Parse(xml);

        Assert.Null(result.Error);
        Assert.False(result.Capped);
        Assert.Equal(2, result.Companies.Count);
        Assert.Equal("Acme & Sons", result.Companies[0].Name);
        Assert.Equal("g-1", result.Companies[0].Guid);
        Assert.Equal("20240401", result.Companies[0].BooksFrom);
        Assert.Equal(120, result.Companies[0].AltMstId);
        Assert.Equal(4500, result.Companies[0].AltVchId);
        Assert.Null(result.Companies[1].AltVchId); // 0 = none
    }

    [Fact]
    public void IgnoresCompanyNameTags_UsesAttributeWhenNoNameElement_ReportsLineError()
    {
        var xml = "<ENVELOPE><COMPANYNAME>x</COMPANYNAME><COMPANY RESERVEDNAME=\"r\" NAME=\"Only Attr\"><GUID>g</GUID></COMPANY></ENVELOPE>";
        var result = TallyCompanyListParser.Parse(xml);
        var company = Assert.Single(result.Companies);
        Assert.Equal("Only Attr", company.Name);

        Assert.Equal("Could not find Report", TallyCompanyListParser.Parse("<RESPONSE><LINEERROR>Could not find Report</LINEERROR></RESPONSE>").Error);
        Assert.Empty(TallyCompanyListParser.Parse("not xml at all <COMPANY").Companies);
    }

    [Fact]
    public void CapsTheList_AndDecodesUtf16WithBom()
    {
        var many = Enumerable.Range(0, TallyCompanyListParser.MaxCompanies + 5).Select(i => ($"C{i}", $"g{i}", 1L, 1L)).ToArray();
        var capped = TallyCompanyListParser.Parse(CompanyList(many));
        Assert.True(capped.Capped);
        Assert.Equal(TallyCompanyListParser.MaxCompanies, capped.Companies.Count);

        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(CompanyList(("Ünïcode Co", "g", 1, 2)))).ToArray();
        Assert.Equal("Ünïcode Co", TallyCompanyListParser.Parse(TallyCompanyListParser.Decode(utf16)).Companies[0].Name);
    }
}

public sealed class TallyInventoryServiceTests
{
    private static readonly AgentIdentity Identity = new() { AgentId = "agent-1", ServerId = "srv-1", MachineId = "m", MachineName = "n", AgentVersion = "1" };

    private sealed class NoPorts : IListeningPortSource
    {
        public IReadOnlyList<ListeningPort> GetListeningPorts() => [];
    }

    private sealed class Rig : IDisposable
    {
        public required TallyInventoryService Service { get; init; }
        public required TallyHttpGateway Gateway { get; init; }
        public required OutgoingMessageChannel Outgoing { get; init; }
        public required MutableTime Time { get; init; }
        public required FakeLoad Load { get; init; }
        public bool Connected { get; set; } = true;

        public void Dispose() => Gateway.Dispose();
    }

    private static Rig NewRig(params int[] ports)
    {
        var options = Options.Create(new TallyGatewayOptions { AllowedPorts = ports, AllowDiscoveredTallyPorts = false, ConnectTimeoutSeconds = 2 });
        var time = new MutableTime(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        var load = new FakeLoad(10);
        var gateway = new TallyHttpGateway(options, NullLogger<TallyHttpGateway>.Instance, load: load);
        var outgoing = new OutgoingMessageChannel();
        Rig? rig = null;
        var service = new TallyInventoryService(
            new TallyPortAllowlist(options, new NoPorts(), time, NullLogger<TallyPortAllowlist>.Instance),
            gateway, options, Identity, outgoing, () => rig!.Connected, time,
            NullLogger<TallyInventoryService>.Instance, sessionOf: _ => 3);
        rig = new Rig { Service = service, Gateway = gateway, Outgoing = outgoing, Time = time, Load = load };
        return rig;
    }

    private static async Task<string?> NextSent(OutgoingMessageChannel outgoing)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            await foreach (var json in outgoing.ReadAllAsync(cts.Token))
            {
                return json;
            }
        }
        catch (OperationCanceledException)
        {
        }

        return null;
    }

    [Fact]
    public async Task Startup_ThenSilent_ThenChange_ThenHeartbeat()
    {
        long vch = 100;
        await using var tally = FakeTally.Start(_ => FakeTally.Ok(TallyCompanyListParserTests.CompanyList(("Acme", "g-1", 10, Interlocked.Read(ref vch)))));
        using var rig = NewRig(tally.Port);

        var first = await rig.Service.RunOnceAsync(CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal(TallyInventoryReasons.Startup, first.Reason);
        var instance = Assert.Single(first.Instances);
        Assert.True(instance.Reachable);
        Assert.Equal(tally.Port, instance.Port);
        Assert.Equal(100, Assert.Single(instance.Companies).AltVchId);

        // Wire shape the backend reads.
        var json = await NextSent(rig.Outgoing);
        using (var doc = JsonDocument.Parse(json!))
        {
            Assert.Equal("TALLY_INVENTORY", doc.RootElement.GetProperty("type").GetString());
            Assert.Equal("srv-1", doc.RootElement.GetProperty("serverId").GetString());
            Assert.Equal(100, doc.RootElement.GetProperty("instances")[0].GetProperty("companies")[0].GetProperty("altVchId").GetInt64());
        }

        Assert.Null(await rig.Service.RunOnceAsync(CancellationToken.None)); // nothing changed

        Interlocked.Exchange(ref vch, 101); // a voucher was saved in Tally
        var change = await rig.Service.RunOnceAsync(CancellationToken.None);
        Assert.Equal(TallyInventoryReasons.Change, change!.Reason);
        Assert.True(change.Seq > first.Seq);

        rig.Time.Now = rig.Time.Now.AddMinutes(6);
        Assert.Equal(TallyInventoryReasons.Heartbeat, (await rig.Service.RunOnceAsync(CancellationToken.None))!.Reason);
    }

    [Fact]
    public async Task Disconnected_SendsNothing_AndReconnect_ResendsFullInventory()
    {
        await using var tally = FakeTally.Start(_ => FakeTally.Ok(TallyCompanyListParserTests.CompanyList(("Acme", "g-1", 1, 1))));
        using var rig = NewRig(tally.Port);
        Assert.NotNull(await rig.Service.RunOnceAsync(CancellationToken.None));

        rig.Connected = false;
        Assert.Null(await rig.Service.RunOnceAsync(CancellationToken.None));

        rig.Connected = true;
        Assert.Equal(TallyInventoryReasons.Startup, (await rig.Service.RunOnceAsync(CancellationToken.None))!.Reason);
    }

    [Fact]
    public async Task UnreachableTally_IsReported_NotThrown()
    {
        using var rig = NewRig(FakeTally.FreePort());
        var message = await rig.Service.RunOnceAsync(CancellationToken.None);
        var instance = Assert.Single(message!.Instances);
        Assert.False(instance.Reachable);
        Assert.Empty(instance.Companies);
        Assert.NotNull(instance.Error);
    }

    [Fact]
    public async Task BusyPort_KeepsLastKnownCompanies_AsStale_WithoutAChange()
    {
        // The "user" request hangs inside fake Tally until the test cancels it: no timing assumptions (slow CI safe).
        await using var tally = FakeTally.Start(req => req.Body.Contains("CloudOrcLoadedCompanies", StringComparison.Ordinal)
            ? FakeTally.Ok(TallyCompanyListParserTests.CompanyList(("Acme", "g-1", 5, 6)))
            : FakeTally.Hang);
        using var rig = NewRig(tally.Port);
        Assert.NotNull(await rig.Service.RunOnceAsync(CancellationToken.None));
        Assert.Equal(1, tally.Requests);

        // A user-driven request holds the port (the gate is taken synchronously inside PostAsync).
        using var userCts = new CancellationTokenSource();
        var userCall = rig.Gateway.PostAsync(new ValidatedTallyRequest(tally.Port, Encoding.UTF8.GetBytes("<ENVELOPE>user</ENVELOPE>"), 60, 1024,
            TallyContentTypes.Xml, [], "n", 0), userCts.Token);
        for (var i = 0; i < 600 && tally.Requests < 2; i++)
        {
            await Task.Delay(50);
        }

        Assert.Equal(2, tally.Requests);
        Assert.Null(await rig.Service.RunOnceAsync(CancellationToken.None)); // stale data is not a "change"
        Assert.Equal(2, tally.Requests); // the scan did not queue behind the user

        rig.Time.Now = rig.Time.Now.AddMinutes(6);
        var heartbeat = await rig.Service.RunOnceAsync(CancellationToken.None);
        var instance = Assert.Single(heartbeat!.Instances);
        Assert.True(instance.Stale);
        Assert.Equal(6, Assert.Single(instance.Companies).AltVchId);
        Assert.Equal(2, tally.Requests);

        userCts.Cancel();
        try
        {
            await userCall;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task HotMachine_SkipsTheScan_ButNotTheFirstOne()
    {
        await using var tally = FakeTally.Start(_ => FakeTally.Ok(TallyCompanyListParserTests.CompanyList(("Acme", "g-1", 1, 1))));
        using var rig = NewRig(tally.Port);
        rig.Load.Cpu = 99;

        Assert.NotNull(await rig.Service.RunOnceAsync(CancellationToken.None));
        Assert.Equal(1, tally.Requests);

        Assert.Null(await rig.Service.RunOnceAsync(CancellationToken.None));
        Assert.Equal(1, tally.Requests);

        rig.Load.Cpu = 20;
        await rig.Service.RunOnceAsync(CancellationToken.None);
        Assert.Equal(2, tally.Requests);
    }

    [Fact]
    public void Fingerprint_IgnoresLatencyAndStaleness()
    {
        var a = new TallyInventoryInstance { Port = 9000, ProcessId = 1, Reachable = true, LatencyMs = 5, Companies = [new TallyInventoryCompany { Name = "A", Guid = "g", AltVchId = 3 }] };
        var b = new TallyInventoryInstance { Port = 9000, ProcessId = 1, Reachable = true, LatencyMs = 900, Stale = true, Companies = a.Companies };
        var c = new TallyInventoryInstance { Port = 9000, ProcessId = 1, Reachable = true, Companies = [new TallyInventoryCompany { Name = "A", Guid = "g", AltVchId = 4 }] };
        Assert.Equal(TallyInventoryService.Fingerprint([a]), TallyInventoryService.Fingerprint([b]));
        Assert.NotEqual(TallyInventoryService.Fingerprint([a]), TallyInventoryService.Fingerprint([c]));
    }
}

public sealed class TallyGovernorTests
{
    private static ValidatedTallyRequest Request(int port) =>
        new(port, Encoding.UTF8.GetBytes("<ENVELOPE/>"), 10, 1024, TallyContentTypes.Xml, [], Guid.NewGuid().ToString(), 0);

    /// <summary>
    /// In-memory Tally: counts how many requests are inside it at once and holds each one with an async delay.
    /// No sockets, no blocked thread-pool threads - deterministic on a 2-CPU CI runner under full-suite load.
    /// </summary>
    private sealed class ConcurrencyHandler(int holdMs) : ITallyTransport
    {
        private int _active;
        private int _max;
        private int _requests;

        public int Max => Volatile.Read(ref _max);

        public int Requests => Volatile.Read(ref _requests);

        public void ResetMax() => Volatile.Write(ref _max, 0);

        public async Task<TallyWireResponse> SendAsync(TallyWireRequest request, TallyCallProgress progress, TimeSpan connectTimeout, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            var now = Interlocked.Increment(ref _active);
            int seen;
            while ((seen = Volatile.Read(ref _max)) < now && Interlocked.CompareExchange(ref _max, now, seen) != seen)
            {
            }

            try
            {
                await Task.Delay(holdMs, cancellationToken);
                return new TallyWireResponse(200, Encoding.UTF8.GetBytes("<ENVELOPE/>"), false);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }

    private static TallyHttpGateway Gateway(ConcurrencyHandler handler, FakeLoad load, int maxTotal = 8) =>
        new(Options.Create(new TallyGatewayOptions { MaxConcurrentTotal = maxTotal }), NullLogger<TallyHttpGateway>.Instance, handler, load);

    [Fact]
    public void EffectiveLimit_FollowsCpu()
    {
        var load = new FakeLoad(null);
        using var gateway = Gateway(new ConcurrencyHandler(0), load);
        Assert.Equal(8, gateway.EffectiveTotalLimit());
        Assert.False(gateway.UnderPressure);
        load.Cpu = 50;
        Assert.Equal(8, gateway.EffectiveTotalLimit());
        load.Cpu = 88;
        Assert.Equal(4, gateway.EffectiveTotalLimit());
        Assert.True(gateway.UnderPressure);
        load.Cpu = 97;
        Assert.Equal(1, gateway.EffectiveTotalLimit());

        using var off = new TallyHttpGateway(Options.Create(new TallyGatewayOptions { MaxConcurrentTotal = 8, CpuSoftLimitPercent = 0 }),
            NullLogger<TallyHttpGateway>.Instance, new ConcurrencyHandler(0), load);
        Assert.Equal(8, off.EffectiveTotalLimit());
    }

    [Fact]
    public async Task HotMachine_RunsOneCallAtATime_AcrossPorts_CoolMachine_InParallel()
    {
        var handler = new ConcurrencyHandler(200);
        var load = new FakeLoad(99);
        using var gateway = Gateway(handler, load);

        var hot = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => gateway.PostAsync(Request(9000 + i), CancellationToken.None)));
        Assert.All(hot, r => Assert.True(r.Ok, r.Error?.Message));
        Assert.Equal(1, handler.Max);
        Assert.Equal(0, gateway.InFlight);

        // Soft limit: half of 8.
        load.Cpu = 88;
        handler.ResetMax();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => gateway.PostAsync(Request(9100 + i), CancellationToken.None)));
        Assert.InRange(handler.Max, 2, 4);

        // Cool machine: four ports run together.
        load.Cpu = 10;
        handler.ResetMax();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => gateway.PostAsync(Request(9200 + i), CancellationToken.None)));
        Assert.True(handler.Max > 1, $"max {handler.Max}");
        Assert.Equal(0, gateway.InFlight);
    }

    [Fact]
    public async Task BackgroundCall_DoesNotWait_WhenTheServerIsAtItsLimit()
    {
        var handler = new ConcurrencyHandler(5000);
        var load = new FakeLoad(99);
        using var gateway = Gateway(handler, load);
        using var cts = new CancellationTokenSource();

        var running = gateway.PostAsync(Request(9000), cts.Token);
        while (gateway.InFlight == 0)
        {
            await Task.Delay(10);
        }

        var background = await gateway.PostAsync(Request(9001), CancellationToken.None, waitForSlot: false);
        Assert.Equal(TallyErrorCodes.Busy, background.Error?.Code);
        Assert.Equal(1, handler.Requests); // the background request was never sent

        cts.Cancel(); // agent shutdown: the held call ends, its slot is released
        try
        {
            await running;
        }
        catch (OperationCanceledException)
        {
        }

        Assert.Equal(0, gateway.InFlight);
    }
}

public sealed class TallyGzipTests
{
    private const long Now = 1800000000;
    private const string HexKey = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private static string Params(string? acceptEncoding)
    {
        var body = Encoding.UTF8.GetBytes("<ENVELOPE/>");
        var p = new Dictionary<string, object?>
        {
            ["v"] = 1, ["host"] = "127.0.0.1", ["port"] = 9000, ["bodyBase64"] = Convert.ToBase64String(body),
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(body)), ["timeoutSec"] = 60, ["maxResponseBytes"] = 2097152,
            ["issuedAt"] = Now, ["expiresAt"] = Now + 180, ["nonce"] = Guid.NewGuid().ToString()
        };
        if (acceptEncoding is not null)
        {
            p["acceptEncoding"] = acceptEncoding;
        }

        return JsonSerializer.Serialize(p);
    }

    private static TallyValidation Validate(string json, byte[]? key = null)
    {
        using var doc = JsonDocument.Parse(json);
        return new TallyRequestValidator(new TallyNonceCache(new FixedTime(Now)))
            .Validate(doc.RootElement, new TallyValidationContext("srv-42", "cmd-1", Now, p => p == 9000, key, false));
    }

    [Fact]
    public void Validator_AcceptsGzip_RefusesOtherEncodings()
    {
        Assert.Equal(TallyBodyEncodings.Gzip, Validate(Params("gzip")).Request!.AcceptEncoding);
        Assert.Null(Validate(Params(null)).Request!.AcceptEncoding);
        Assert.Equal(TallyErrorCodes.InvalidParameters, Validate(Params("br")).Code);
    }

    // Vector produced by the backend builder (buildTallyHttpPostCommand with acceptEncoding:'gzip').
    private const string BackendGzipVector =
        """{"v":1,"host":"127.0.0.1","port":9000,"bodyBase64":"PEVOVkVMT1BFLz4=","sha256":"fb1d8b84c40ea881a94550c849b9b4ee00f22ed57075fdc9bea37a5acc268df8","timeoutSec":60,"maxResponseBytes":2097152,"issuedAt":1800000000,"expiresAt":1800000180,"nonce":"11111111-2222-3333-4444-555555555555","acceptEncoding":"gzip","signature":"tRTHJuLJtwDyjX15yiUy1q-I18umflRhZzVgj4a9YXs"}""";

    [Fact]
    public void AcceptEncoding_IsCoveredByTheHmac()
    {
        var key = TallyRequestValidator.ParseKey(HexKey)!;
        var json = BackendGzipVector;
        Assert.True(Validate(json, key).Ok, Validate(json, key).Message);

        // Stripping acceptEncoding (or adding it) after signing breaks the signature.
        var stripped = json.Replace(",\"acceptEncoding\":\"gzip\"", string.Empty, StringComparison.Ordinal);
        Assert.Equal(TallyErrorCodes.SignatureInvalid, Validate(stripped, key).Code);
    }

    [Fact]
    public void GzipBody_RoundTrips_KeepsTheRawHash_AndSkipsSmallBodies()
    {
        var raw = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("<VOUCHER><AMOUNT>100.00</AMOUNT></VOUCHER>", 500)));
        var original = new TallyHttpPostResult
        {
            Ok = true, HttpStatus = 200, BodyBase64 = Convert.ToBase64String(raw), BodySha256 = Convert.ToHexStringLower(SHA256.HashData(raw))
        };

        var gz = TallyHttpPostHandler.GzipBody(original);

        Assert.Equal(TallyBodyEncodings.Gzip, gz.BodyEncoding);
        Assert.Equal(original.BodySha256, gz.BodySha256);
        var compressed = Convert.FromBase64String(gz.BodyBase64!);
        Assert.True(compressed.Length * 5 < raw.Length, $"{compressed.Length} vs {raw.Length}");
        using var input = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        Assert.Equal(raw, output.ToArray());

        var small = new TallyHttpPostResult { Ok = true, HttpStatus = 200, BodyBase64 = Convert.ToBase64String(new byte[10]) };
        Assert.Same(small, TallyHttpPostHandler.GzipBody(small));
        var failed = TallyHttpPostResult.Fail(TallyErrorCodes.TallyTimeout, "x");
        Assert.Same(failed, TallyHttpPostHandler.GzipBody(failed));
    }
}
