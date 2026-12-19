using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Tally;
using CloudOrc.ControlAgent.Backend;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.Transport;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>Stores the server's Tally token between restarts (the token is a secret: never in plain text).</summary>
public interface ITallyLinkTokenStore
{
    string? Load();

    void Save(string token);

    void Clear();
}

/// <summary>{DataDirectory}\tally-link.dat, DPAPI LocalMachine (only this machine's services can read it).</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiTallyLinkTokenStore(IOptions<ControlAgentOptions> options, ILogger<DpapiTallyLinkTokenStore> logger) : ITallyLinkTokenStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CloudOrc.ControlAgent.TallyLink.v1");
    private string FilePath => Path.Combine(options.Value.DataDirectory, "tally-link.dat");

    public string? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), Entropy, DataProtectionScope.LocalMachine);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The stored Tally token could not be read; link the server again.");
            return null;
        }
    }

    public void Save(string token)
    {
        Directory.CreateDirectory(options.Value.DataDirectory);
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.LocalMachine);
        var tmp = FilePath + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, FilePath, overwrite: true);
    }

    public void Clear()
    {
        try
        {
            File.Delete(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete the stored Tally token.");
        }
    }
}

/// <summary>What the tray shows about this server's Tally link.</summary>
public sealed record TallyLinkSnapshot(bool HasToken, bool Linked, string? Code, string? Message, string? ServerName);

/// <summary>
/// CloudOrc SERVER mode of the Tally Agent token (Aiky Fusion §12). The server's Control Agent is already enrolled and
/// connected; the token (from the portal: Add machine → CloudOrc Server) only links THIS server's Tally:
/// <list type="bullet">
/// <item>installer / tray / <c>tally-link --token</c> → <see cref="LinkAsync"/> sends TALLY_LINK {requestId, token} on
/// the agent's own authenticated WebSocket and waits for TALLY_LINK_ACK. The backend accepts it only when the token was
/// made for this server (TOKEN_WRONG_SERVER otherwise), so the token works on exactly one system.</item>
/// <item>accepted → the token is kept (DPAPI) and sent again after every reconnect (HELLO_ACK), so a revoked token is
/// noticed and shown in the tray ("Reconnect" then asks for a token again).</item>
/// <item>an unsolicited ACK (the portal revoked the token) updates the state at once.</item>
/// </list>
/// </summary>
public sealed class TallyLinkService : IHostedService
{
    /// <summary>Codes after which the stored token is useless (never re-sent).</summary>
    private static readonly HashSet<string> FinalCodes = new(StringComparer.Ordinal)
    {
        "TOKEN_REVOKED", "TOKEN_UNKNOWN", "TOKEN_WRONG_SERVER", "TOKEN_WRONG_MODE", "TOKEN_INVALID", "NOT_A_SERVER",
    };

    private readonly BackendLinkState _link;
    private readonly OutgoingMessageChannel _outgoing;
    private readonly ITallyLinkTokenStore _store;
    private readonly ILogger<TallyLinkService> _logger;
    private readonly TimeSpan _ackTimeout;
    private readonly bool _allowInsecureHttp;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<TallyLinkAck>> _pending = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();
    private TallyLinkSnapshot _state;

    public TallyLinkService(
        BackendLinkState link,
        OutgoingMessageChannel outgoing,
        ITallyLinkTokenStore store,
        IOptions<ActivationOptions> activationOptions,
        ILogger<TallyLinkService> logger,
        TimeSpan? ackTimeout = null)
    {
        _link = link;
        _outgoing = outgoing;
        _store = store;
        _logger = logger;
        _ackTimeout = ackTimeout ?? TimeSpan.FromSeconds(30);
        _allowInsecureHttp = activationOptions.Value.DevelopmentAllowInsecureHttp;
        var has = store.Load() is not null;
        _state = new TallyLinkSnapshot(has, false, null, has ? "Checking the Tally token with CloudOrc..." : null, null);
    }

    public TallyLinkSnapshot Current
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _link.MessageReceived += OnMessage;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _link.MessageReceived -= OnMessage;
        foreach (var p in _pending.Values)
        {
            p.TrySetCanceled(cancellationToken);
        }

        return Task.CompletedTask;
    }

    /// <summary>Link this server's Tally with a server token. → (ok, readable error).</summary>
    public async Task<(bool Ok, string? Error)> LinkAsync(string rawToken, CancellationToken cancellationToken)
    {
        if (!TallyAgentToken.TryParse(rawToken, _allowInsecureHttp, out var data, out var parseError))
        {
            return (false, parseError);
        }

        if (!data!.IsServer)
        {
            return (false, TallyAgentToken.WrongModeMessage(data.Mode));
        }

        if (!_link.IsConnected)
        {
            return (false, "This server's CloudOrc Agent is not connected to CloudOrc right now. Check the internet connection and try again.");
        }

        var ack = await SendAsync(rawToken.Trim(), cancellationToken).ConfigureAwait(false);
        if (ack is null)
        {
            return (false, "CloudOrc did not answer in time. Try again.");
        }

        Apply(ack, rawToken.Trim());
        return ack.Ok ? (true, null) : (false, ack.Message ?? "CloudOrc refused the Tally token.");
    }

    private async Task<TallyLinkAck?> SendAsync(string token, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<TallyLinkAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = tcs;
        try
        {
            var json = JsonSerializer.Serialize(new TallyLinkMessage { RequestId = requestId, Token = token });
            if (!_outgoing.TryEnqueue(json))
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_ackTimeout);
            await using (timeout.Token.Register(() => tcs.TrySetCanceled()).ConfigureAwait(false))
            {
                return await tcs.Task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    private void OnMessage(string type, string json)
    {
        if (type == "HELLO_ACK")
        {
            // Reconnected: confirm the stored token is still valid (it may have been revoked while offline).
            var token = _store.Load();
            if (token is not null)
            {
                _ = Task.Run(async () =>
                {
                    var ack = await SendAsync(token, CancellationToken.None).ConfigureAwait(false);
                    if (ack is not null)
                    {
                        Apply(ack, token);
                    }
                });
            }

            return;
        }

        if (type != TallyLinkMessageTypes.Ack)
        {
            return;
        }

        TallyLinkAck? ack;
        try
        {
            ack = JsonSerializer.Deserialize<TallyLinkAck>(json);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Unreadable TALLY_LINK_ACK; ignoring it.");
            return;
        }

        if (ack is null)
        {
            return;
        }

        if (ack.RequestId is { Length: > 0 } id && _pending.TryGetValue(id, out var waiting))
        {
            waiting.TrySetResult(ack);
            return;
        }

        // Pushed by CloudOrc (e.g. the token was revoked in the portal).
        Apply(ack, null);
    }

    private void Apply(TallyLinkAck ack, string? token)
    {
        if (ack.Ok)
        {
            if (token is not null)
            {
                _store.Save(token);
            }

            _logger.LogInformation("Tally token linked ({Server}).", ack.ServerName ?? "this server");
        }
        else if (ack.Code is not null && FinalCodes.Contains(ack.Code))
        {
            _store.Clear();
            _logger.LogWarning("Tally token refused by CloudOrc: {Code} {Message}", ack.Code, ack.Message);
        }

        var has = _store.Load() is not null;
        lock (_sync)
        {
            _state = new TallyLinkSnapshot(has, ack.Ok, ack.Code, ack.Message, ack.ServerName ?? _state.ServerName);
        }
    }
}
