using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.Outbox;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector.State;

public sealed record ConnectorIdentity(string ConnectorId, string? OrganizationName, DateTimeOffset RegisteredAt);

/// <summary>
/// Connector credential: DPAPI (LocalMachine scope, fixed entropy) in {state}\credential.dat; the
/// non-secret identity (connectorId, organisation) in {state}\connector.json. The credential is never logged.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class CredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CloudOrc.TallyConnector.credential.v1");
    private readonly string _directory;
    private readonly ILogger<CredentialStore> _logger;

    public CredentialStore(IOptions<TallyConnectorOptions> options, ILogger<CredentialStore> logger)
        : this(options.Value.ResolvedStateDirectory, logger)
    {
    }

    public CredentialStore(string directory, ILogger<CredentialStore> logger, bool hardenDirectoryAcl = true)
    {
        _directory = directory;
        _logger = logger;
        _hardenDirectoryAcl = hardenDirectoryAcl;
    }

    private readonly bool _hardenDirectoryAcl;

    public string CredentialPath => Path.Combine(_directory, "credential.dat");

    public string IdentityPath => Path.Combine(_directory, "connector.json");

    public void Save(ConnectorIdentity identity, string credential)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(credential);
        Directory.CreateDirectory(_directory);
        if (_hardenDirectoryAcl)
        {
            StateDirectorySecurity.TryHarden(_directory, _logger);
        }
        var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(credential), Entropy, DataProtectionScope.LocalMachine);
        WriteAtomic(CredentialPath, protectedBytes);
        WriteAtomic(IdentityPath, JsonSerializer.SerializeToUtf8Bytes(identity, ConnectorJson.Options));
    }

    public ConnectorIdentity? LoadIdentity()
    {
        try
        {
            return File.Exists(IdentityPath) ? JsonSerializer.Deserialize<ConnectorIdentity>(File.ReadAllBytes(IdentityPath), ConnectorJson.Options) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not read {Path}: {Error}", IdentityPath, ex.Message);
            return null;
        }
    }

    public string? LoadCredential()
    {
        try
        {
            if (!File.Exists(CredentialPath))
            {
                return null;
            }

            var plain = ProtectedData.Unprotect(File.ReadAllBytes(CredentialPath), Entropy, DataProtectionScope.LocalMachine);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Stored connector credential could not be read ({Type}); re-activation required.", ex.GetType().Name);
            return null;
        }
    }

    public DateTime? CredentialWriteTimeUtc() => File.Exists(CredentialPath) ? File.GetLastWriteTimeUtc(CredentialPath) : null;

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }
}
