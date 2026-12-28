using CloudOrc.Agent.Contracts.Tally;
using CloudOrc.ControlAgent.Tally;
using CloudOrc.TallyConnector.Api;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CloudOrc.ControlAgent.Tests.Tally;

public sealed class TallyHostManagerTests : IDisposable
{
    private const string Sub = "624f76b4-1288-40ee-9bcf-58cd3d652853";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tally-agent-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class FakeApi(int registerStatus = 200) : ICloudOrcApi
    {
        public int Registers;
        public int Heartbeats;

        public Task<ApiResult<RegisterResponse>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Registers);
            return Task.FromResult(registerStatus == 200
                ? new ApiResult<RegisterResponse>(200, new RegisterResponse("wac_1", "secret-credential", "Org"), null, null)
                : new ApiResult<RegisterResponse>(registerStatus, null, null, "refused"));
        }

        public Task<ApiResult<HeartbeatResponse>> HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Heartbeats);
            return Task.FromResult(new ApiResult<HeartbeatResponse>(200, new HeartbeatResponse(null), null, null));
        }

        public Task<ApiResult<EventsResponse>> SendEventsAsync(EventsRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ApiResult<EventsResponse>(200, new EventsResponse([]), null, null));

        public Task<ApiResult<object>> SendPartiesAsync(PartiesRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ApiResult<object>(200, null, null, null));

        public Task<ApiResult<DocumentResponse>> UploadDocumentAsync(string filePath, CancellationToken cancellationToken) =>
            Task.FromResult(new ApiResult<DocumentResponse>(200, null, null, null));

        public Task<ApiResult<DocumentResponse>> UploadPrintAsync(string html, string fileName, CancellationToken cancellationToken) =>
            Task.FromResult(new ApiResult<DocumentResponse>(200, null, null, null));
    }

    private sealed class FakeLegacy : ILegacyTallyServices
    {
        public List<string> Present { get; } = [];
        public List<string> Removed { get; } = [];

        public bool RemoveIfPresent(string serviceName)
        {
            if (!Present.Remove(serviceName))
            {
                return false;
            }

            Removed.Add(serviceName);
            return true;
        }

        public bool AnyLeft() => Present.Count > 0;
    }

    private TallyHostManager Manager(FakeApi api, FakeLegacy? legacy = null) =>
        new(new TallyOptions { StateRoot = Path.Combine(_root, "state"), LegacyBinRoot = Path.Combine(_root, "bin"), PollIntervalSeconds = 15 },
            NullLoggerFactory.Instance, legacy ?? new FakeLegacy(), NullLogger<TallyHostManager>.Instance,
            (_, services) =>
            {
                services.RemoveAll<ICloudOrcApi>();
                services.AddSingleton<ICloudOrcApi>(api);
                return services;
            });

    private string TallyFolder(string iniText = "[Tally]\r\nUser Interface=Yes\r\nServerPort=9000\r\n")
    {
        var dir = Path.Combine(_root, "ws", "Tally");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "tally.ini"), iniText);
        File.WriteAllText(Path.Combine(dir, "tally.exe"), "x");
        return dir;
    }

    private static TallyApplyParameters Apply(string? ini = null, string? searchRoot = null, string? code = "WATC-ABCD-EFGH-JKLM", int port = 9101) => new()
    {
        SubscriptionId = Sub,
        ApiBaseUrl = "https://api.example.test",
        ActivationCode = code,
        TallyPort = port,
        WindowsUsers = "user1",
        TallyIni = ini,
        SearchRoot = searchRoot,
    };

    private static async Task WaitFor(Func<bool> condition)
    {
        // Up to 30 s (returns as soon as the condition holds): a busy 2-CPU CI runner can be slow.
        for (var i = 0; i < 600 && !condition(); i++)
        {
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task Apply_activates_at_once_runs_the_connector_sets_the_port_and_replaces_the_old_service()
    {
        var api = new FakeApi();
        var legacy = new FakeLegacy();
        legacy.Present.Add(TallyHostManager.LegacyServiceName(Sub));
        Directory.CreateDirectory(Path.Combine(_root, "bin", "old"));
        var tally = TallyFolder();
        await using var m = Manager(api, legacy);

        var result = await m.ApplyAsync(Apply(searchRoot: Path.Combine(_root, "ws")), CancellationToken.None);

        Assert.True(result.Running);
        Assert.True(result.Activated);
        Assert.True(result.LegacyRemoved);
        Assert.Equal("CloudOrcTally_624f76b4", legacy.Removed.Single());
        Assert.False(Directory.Exists(Path.Combine(_root, "bin")));
        Assert.Equal(Path.Combine(tally, "tally.ini"), result.TallyIni);
        var ini = File.ReadAllText(Path.Combine(tally, "tally.ini"));
        Assert.Contains("ServerPort=9101", ini);
        Assert.Contains("Client Server=Both", ini);
        Assert.DoesNotContain("ServerPort=9000", ini);
        Assert.True(File.Exists(Path.Combine(tally, "tally.ini.cloudorc-bak")));
        Assert.Contains(Sub, m.Running);
        Assert.Equal(1, api.Registers);
        await WaitFor(() => api.Heartbeats > 0);
        Assert.True(api.Heartbeats > 0);
        // no secret in the list kept on disk
        var specs = File.ReadAllText(Path.Combine(_root, "state", "agent-subscriptions.json"));
        Assert.DoesNotContain("WATC", specs);
        Assert.Contains(Sub, specs);
    }

    [Fact]
    public async Task A_refused_activation_code_is_reported_in_the_reply_and_nothing_keeps_running()
    {
        await using var m = Manager(new FakeApi(registerStatus: 400));
        var ex = await Assert.ThrowsAsync<TallyCommandException>(() => m.ApplyAsync(Apply(), CancellationToken.None));
        Assert.Equal(TallyReasonCodes.StartFailed, ex.ReasonCode);
        Assert.Contains("not accepted", ex.Message);
        Assert.Empty(m.Running);
        Assert.False(File.Exists(Path.Combine(_root, "state", "agent-subscriptions.json")));
    }

    [Fact]
    public async Task CloudOrc_unreachable_is_reported_in_the_reply()
    {
        await using var m = Manager(new FakeApi(registerStatus: 503));
        var ex = await Assert.ThrowsAsync<TallyCommandException>(() => m.ApplyAsync(Apply(), CancellationToken.None));
        Assert.Contains("could not be reached", ex.Message);
    }

    [Fact]
    public async Task After_an_agent_restart_the_connector_starts_again_without_a_new_code()
    {
        var api = new FakeApi();
        await using (var first = Manager(api))
        {
            await first.ApplyAsync(Apply(), CancellationToken.None);
        }

        await using var second = Manager(api);
        await second.StartAsync(CancellationToken.None);
        await WaitFor(() => second.Running.Count > 0);
        Assert.Contains(Sub, second.Running);
        Assert.Equal(1, api.Registers);
    }

    [Fact]
    public async Task Apply_again_with_a_stored_credential_needs_no_code()
    {
        var api = new FakeApi();
        await using var m = Manager(api);
        await m.ApplyAsync(Apply(), CancellationToken.None);
        var again = await m.ApplyAsync(Apply(code: null, port: 9102), CancellationToken.None);
        Assert.False(again.Activated);
        Assert.Single(m.Running);
        Assert.Equal(1, api.Registers);
    }

    [Fact]
    public async Task Remove_stops_it_restores_tally_ini_and_deletes_its_state()
    {
        var tally = TallyFolder();
        await using var m = Manager(new FakeApi());
        await m.ApplyAsync(Apply(ini: Path.Combine(tally, "tally.ini")), CancellationToken.None);
        var removed = await m.RemoveAsync(new TallyRemoveParameters { SubscriptionId = Sub }, CancellationToken.None);

        Assert.True(removed);
        Assert.Empty(m.Running);
        Assert.Contains("ServerPort=9000", File.ReadAllText(Path.Combine(tally, "tally.ini")));
        Assert.False(File.Exists(Path.Combine(tally, "tally.ini.cloudorc-bak")));
        Assert.False(Directory.Exists(m.StateDirectoryFor(Sub)));
        Assert.DoesNotContain(Sub, File.ReadAllText(Path.Combine(_root, "state", "agent-subscriptions.json")));
        Assert.False(await m.RemoveAsync(new TallyRemoveParameters { SubscriptionId = Sub }, CancellationToken.None));
    }

    [Theory]
    [InlineData("not-a-guid", 9101, "https://api.example.test", null)]
    [InlineData(Sub, 80, "https://api.example.test", null)]
    [InlineData(Sub, 9101, "http://api.example.test", null)]
    [InlineData(Sub, 9101, "https://api.example.test", "C:\\x\\other.txt")]
    public async Task Bad_parameters_are_refused(string sub, int port, string api, string? ini)
    {
        await using var m = Manager(new FakeApi());
        var p = new TallyApplyParameters { SubscriptionId = sub, TallyPort = port, ApiBaseUrl = api, TallyIni = ini, ActivationCode = "WATC-ABCD-EFGH-JKLM" };
        var ex = await Assert.ThrowsAsync<TallyCommandException>(() => m.ApplyAsync(p, CancellationToken.None));
        Assert.Equal(TallyReasonCodes.Invalid, ex.ReasonCode);
        Assert.Empty(m.Running);
    }

    [Fact]
    public void Ini_editor_inserts_missing_keys_under_the_Tally_section_and_ignores_a_tally_ini_without_tally_exe()
    {
        var dir = Path.Combine(_root, "ini");
        Directory.CreateDirectory(Path.Combine(dir, "lonely"));
        File.WriteAllText(Path.Combine(dir, "lonely", "tally.ini"), "[Tally]\r\n");
        Assert.Null(TallyIniEditor.Find(null, dir));

        var ini = Path.Combine(dir, "tally.ini");
        File.WriteAllText(ini, "[Tally]\r\nUser Interface=Yes\r\n");
        Assert.True(TallyIniEditor.SetPort(ini, 9105, NullLogger.Instance));
        var lines = File.ReadAllLines(ini);
        Assert.Equal("[Tally]", lines[0]);
        Assert.Contains("ServerPort=9105", lines);
        Assert.Contains("Client Server=Both", lines);
        Assert.False(TallyIniEditor.IsTallyIni("relative\\tally.ini"));
    }
}
