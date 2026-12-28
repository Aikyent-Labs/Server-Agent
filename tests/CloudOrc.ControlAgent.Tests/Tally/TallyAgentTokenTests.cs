using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.Agent.Contracts.Enrollment;
using CloudOrc.Agent.Contracts.Tally;
using CloudOrc.ControlAgent.Backend;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.Enrollment;
using CloudOrc.ControlAgent.Tally;
using CloudOrc.ControlAgent.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tests.Tally;

/// <summary>Tally Agent token (Aiky Fusion §12): format, Local PC connect client, CloudOrc server link.</summary>
public sealed class TallyAgentTokenTests
{
    private const string TokenId = "11111111-1111-4111-8111-111111111111";
    private static readonly string Secret = new('A', 43);

    /// <summary>Built by the CloudOrc backend (tally.agentToken.js buildTallyAgentToken) - pins the shared format.</summary>
    private const string BackendServerToken =
        "CLT1.eyJ2IjoxLCJ0IjoiMTExMTExMTEtMTExMS00MTExLTgxMTEtMTExMTExMTExMTExIiwicyI6IkFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUEiLCJhIjoiaHR0cHM6Ly9hcGkuZXhhbXBsZS50ZXN0IiwibSI6InNlcnZlciJ9.bf52f00b";

    private static string Local() => TallyAgentToken.Create(TokenId, Secret, "https://api.example.test", TallyAgentTokenModes.Local);

    private static string Server() => TallyAgentToken.Create(TokenId, Secret, "https://api.example.test", TallyAgentTokenModes.Server);

    // ------------------------------------------------------------------ format

    [Fact]
    public void A_backend_made_token_parses_with_its_id_secret_address_and_mode()
    {
        Assert.True(TallyAgentToken.TryParse(BackendServerToken, out var data, out var error), error);
        Assert.Equal(TokenId, data!.TokenId);
        Assert.Equal(Secret, data.Secret);
        Assert.Equal("https://api.example.test", data.ApiBase);
        Assert.True(data.IsServer);
        Assert.Equal(BackendServerToken, Server());
    }

    [Theory]
    [InlineData("CLB1.abc.12345678", "not a CloudOrc Tally token")]
    [InlineData("ABCD-1234", "not a CloudOrc Tally token")]
    [InlineData("CLT1.onlyonepart", "incomplete")]
    public void Wrong_or_cut_tokens_are_refused_with_a_clear_message(string text, string expected)
    {
        Assert.False(TallyAgentToken.TryParse(text, out _, out var error));
        Assert.Contains(expected, error);
    }

    [Fact]
    public void A_changed_token_is_damaged_and_an_http_address_is_refused()
    {
        var parts = Local().Split('.');
        Assert.False(TallyAgentToken.TryParse($"CLT1.{parts[1]}x.{parts[2]}", out _, out var damaged));
        Assert.Contains("damaged", damaged);

        var http = TallyAgentToken.Create(TokenId, Secret, "http://localhost:8081", TallyAgentTokenModes.Local);
        Assert.False(TallyAgentToken.TryParse(http, out _, out var insecure));
        Assert.Contains("https", insecure);
        Assert.True(TallyAgentToken.TryParse(http, allowInsecureHttp: true, out _, out _));
    }

    // ------------------------------------------------------------------ Local PC connect

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }

    private static EndpointBinding Binding() => new() { MachineId = "machine-1", MachineName = "ACCOUNTS-PC", InstallationId = "inst-1" };

    [Fact]
    public async Task Local_connect_posts_the_token_to_the_address_inside_it_and_returns_the_enrollment()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new EnrollmentResponse { AgentId = "agent-1", ServerId = "ep-1", BackendUrl = "wss://api.example.test/ws/agent", Credential = "cred" })
        });
        TallyAgentToken.TryParse(Local(), out var token, out _);

        var outcome = await new TallyTokenEnrollmentClient(new HttpClient(handler)).ConnectAsync(token!, Local(), Binding(), "1.7.0", CancellationToken.None);

        Assert.True(outcome.IsSuccess, outcome.Error);
        Assert.Equal("https://api.example.test/api/v1/agent/tally/connect", handler.Last!.RequestUri!.ToString());
        using var body = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal(Local(), body.RootElement.GetProperty("token").GetString());
        Assert.Equal("machine-1", body.RootElement.GetProperty("endpoint_binding").GetProperty("machine_id").GetString());
    }

    [Fact]
    public async Task Local_connect_shows_the_backend_message_when_the_token_belongs_to_another_computer()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = JsonContent.Create(new { error = new { code = "TOKEN_BOUND_TO_OTHER_SYSTEM", message = "This token is already connected to SALES-PC." } })
        });
        TallyAgentToken.TryParse(Local(), out var token, out _);

        var outcome = await new TallyTokenEnrollmentClient(new HttpClient(handler)).ConnectAsync(token!, Local(), Binding(), "1.7.0", CancellationToken.None);

        Assert.False(outcome.IsSuccess);
        Assert.Equal("This token is already connected to SALES-PC.", outcome.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task An_answer_that_is_not_from_CloudOrc_never_blames_the_token(HttpStatusCode status)
    {
        // e.g. a stopped tunnel: 404 with an HTML page.
        var handler = new StubHandler(_ => new HttpResponseMessage(status) { Content = new StringContent("<html>offline</html>") });
        TallyAgentToken.TryParse(Local(), out var token, out _);

        var outcome = await new TallyTokenEnrollmentClient(new HttpClient(handler)).ConnectAsync(token!, Local(), Binding(), "1.7.0", CancellationToken.None);

        Assert.False(outcome.IsSuccess);
        Assert.Contains("not reachable", outcome.Error);
        Assert.DoesNotContain("not known", outcome.Error);
    }

    [Fact]
    public async Task A_token_CloudOrc_does_not_know_shows_the_CloudOrc_message()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = JsonContent.Create(new { error = new { code = "TOKEN_UNKNOWN", message = "This Tally token is not known to CloudOrc." } })
        });
        TallyAgentToken.TryParse(Local(), out var token, out _);

        var outcome = await new TallyTokenEnrollmentClient(new HttpClient(handler)).ConnectAsync(token!, Local(), Binding(), "1.7.0", CancellationToken.None);

        Assert.Equal("This Tally token is not known to CloudOrc.", outcome.Error);
    }

    [Fact]
    public async Task A_server_token_is_never_sent_from_a_PC()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("no call expected"));
        TallyAgentToken.TryParse(Server(), out var token, out _);

        var outcome = await new TallyTokenEnrollmentClient(new HttpClient(handler)).ConnectAsync(token!, Server(), Binding(), "1.7.0", CancellationToken.None);

        Assert.False(outcome.IsSuccess);
        Assert.Contains("CloudOrc server", outcome.Error);
        Assert.Null(handler.Last);
    }

    // ------------------------------------------------------------------ CloudOrc server link

    private sealed class MemoryStore : ITallyLinkTokenStore
    {
        public string? Token { get; set; }

        public string? Load() => Token;

        public void Save(string token) => Token = token;

        public void Clear() => Token = null;
    }

    private static (TallyLinkService Service, BackendLinkState Link, OutgoingMessageChannel Out, MemoryStore Store) NewLink(bool connected = true)
    {
        var link = new BackendLinkState();
        if (connected)
        {
            link.MarkConnected(DateTimeOffset.UtcNow);
        }

        var outgoing = new OutgoingMessageChannel();
        var store = new MemoryStore();
        var service = new TallyLinkService(link, outgoing, store, Options.Create(new ActivationOptions()), NullLogger<TallyLinkService>.Instance, TimeSpan.FromSeconds(5));
        service.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        return (service, link, outgoing, store);
    }

    /// <summary>Plays the backend: reads the next TALLY_LINK and answers it.</summary>
    private static async Task<JsonElement> AnswerNextAsync(OutgoingMessageChannel outgoing, BackendLinkState link, object ack)
    {
        await foreach (var json in outgoing.ReadAllAsync(CancellationToken.None))
        {
            using var doc = JsonDocument.Parse(json);
            var msg = doc.RootElement.Clone();
            var reply = JsonSerializer.Serialize(new Dictionary<string, object?>(
                JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(ack))!)
            {
                ["type"] = "TALLY_LINK_ACK",
                ["requestId"] = msg.GetProperty("requestId").GetString()
            });
            link.RaiseMessage("TALLY_LINK_ACK", reply);
            return msg;
        }

        throw new InvalidOperationException("nothing sent");
    }

    [Fact]
    public async Task Server_link_sends_the_token_on_the_socket_and_keeps_it_when_accepted()
    {
        var (service, link, outgoing, store) = NewLink();
        var answer = AnswerNextAsync(outgoing, link, new { ok = true, code = "LINKED", message = "ok", serverName = "SRV-1" });

        var (ok, error) = await service.LinkAsync(Server(), CancellationToken.None);
        var sent = await answer;

        Assert.True(ok, error);
        Assert.Equal("TALLY_LINK", sent.GetProperty("type").GetString());
        Assert.Equal(Server(), sent.GetProperty("token").GetString());
        Assert.Equal(Server(), store.Token);
        Assert.True(service.Current.Linked);
        Assert.Equal("SRV-1", service.Current.ServerName);
    }

    [Fact]
    public async Task Server_link_refused_for_another_server_forgets_the_token_and_says_why()
    {
        var (service, link, outgoing, store) = NewLink();
        var answer = AnswerNextAsync(outgoing, link, new { ok = false, code = "TOKEN_WRONG_SERVER", message = "This token belongs to the server SRV-2, not to this one." });

        var (ok, error) = await service.LinkAsync(Server(), CancellationToken.None);
        await answer;

        Assert.False(ok);
        Assert.Contains("SRV-2", error);
        Assert.Null(store.Token);
        Assert.False(service.Current.Linked);
    }

    [Fact]
    public async Task A_revoke_pushed_by_CloudOrc_unlinks_the_server()
    {
        var (service, link, outgoing, store) = NewLink();
        var answer = AnswerNextAsync(outgoing, link, new { ok = true, code = "LINKED" });
        await service.LinkAsync(Server(), CancellationToken.None);
        await answer;

        link.RaiseMessage("TALLY_LINK_ACK", """{"type":"TALLY_LINK_ACK","requestId":null,"ok":false,"code":"TOKEN_REVOKED","message":"revoked"}""");

        Assert.False(service.Current.Linked);
        Assert.Null(store.Token);
        Assert.Equal("TOKEN_REVOKED", service.Current.Code);
    }

    [Fact]
    public async Task Local_token_or_no_connection_is_refused_before_anything_is_sent()
    {
        var (service, _, _, _) = NewLink();
        var (ok, error) = await service.LinkAsync(Local(), CancellationToken.None);
        Assert.False(ok);
        Assert.Contains("Local PC", error);

        var (offline, _, _, _) = NewLink(connected: false);
        var (ok2, error2) = await offline.LinkAsync(Server(), CancellationToken.None);
        Assert.False(ok2);
        Assert.Contains("not connected", error2);
    }

    [Fact]
    public async Task After_a_reconnect_the_stored_token_is_checked_again()
    {
        var (service, link, outgoing, store) = NewLink();
        store.Token = Server();
        var answer = AnswerNextAsync(outgoing, link, new { ok = true, code = "LINKED", serverName = "SRV-1" });

        link.RaiseMessage("HELLO_ACK", """{"type":"HELLO_ACK"}""");
        var sent = await answer.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);

        Assert.Equal(Server(), sent.GetProperty("token").GetString());
        Assert.True(service.Current.Linked);
    }
}
