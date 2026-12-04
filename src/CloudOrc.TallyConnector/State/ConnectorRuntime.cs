using System.Text.Json;
using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Outbox;
using Microsoft.Extensions.Logging;

namespace CloudOrc.TallyConnector.State;

/// <summary>Source of the bearer credential + connector id; tests use a fixed implementation.</summary>
public interface ICredentialSource
{
    string? ConnectorId { get; }
    string? Credential { get; }
}

/// <summary>
/// Shared in-process state: current credential (reloaded when credential.dat changes, so an
/// `--activate` run while the service is up takes effect), the "re-activation required" stop flag after a
/// 401, and the last server config from the heartbeat (persisted so detection continues offline).
/// </summary>
public sealed class ConnectorRuntime(CredentialStore credentials, ConnectorStore store, ILogger<ConnectorRuntime> logger) : ICredentialSource
{
    private const string ConfigKey = "server_config";
    private readonly Lock _sync = new();
    private DateTime? _loadedWriteTime;
    private string? _credential;
    private string? _connectorId;
    private bool _authInvalid;

    public string? ConnectorId { get { lock (_sync) { return _connectorId; } } }

    public string? Credential { get { lock (_sync) { return _authInvalid ? null : _credential; } } }

    public bool AuthInvalid { get { lock (_sync) { return _authInvalid; } } }

    public bool IsActivated { get { lock (_sync) { return _credential is not null && _connectorId is not null && !_authInvalid; } } }

    /// <summary>Loads (or re-loads after a new activation) the credential from disk.</summary>
    public void Refresh()
    {
        var writeTime = credentials.CredentialWriteTimeUtc();
        lock (_sync)
        {
            if (writeTime == _loadedWriteTime && (_credential is not null || writeTime is null))
            {
                return;
            }
        }

        var credential = credentials.LoadCredential();
        var identity = credentials.LoadIdentity();
        lock (_sync)
        {
            var changed = _loadedWriteTime is not null && writeTime != _loadedWriteTime;
            _loadedWriteTime = writeTime;
            _credential = credential;
            _connectorId = identity?.ConnectorId;
            if (changed && credential is not null)
            {
                _authInvalid = false;
                logger.LogInformation("New connector credential loaded (connector {ConnectorId}).", _connectorId);
            }
        }
    }

    public void MarkAuthInvalid()
    {
        lock (_sync)
        {
            if (_authInvalid)
            {
                return;
            }

            _authInvalid = true;
        }

        logger.LogError("CloudOrc rejected the connector credential (HTTP 401) - re-activation required. Run: CloudOrc.TallyConnector.exe --activate WATC-XXXX-XXXX");
    }

    public ServerConfig? LoadServerConfig()
    {
        var json = store.GetValue(ConfigKey);
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ServerConfig>(json, ConnectorJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void SaveServerConfig(ServerConfig config) =>
        store.SetValue(ConfigKey, JsonSerializer.Serialize(config, ConnectorJson.Options));
}
