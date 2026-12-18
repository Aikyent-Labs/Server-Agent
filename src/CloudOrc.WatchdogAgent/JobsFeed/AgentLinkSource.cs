using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Enrollment;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CloudOrc.WatchdogAgent.JobsFeed;

/// <summary>Where and as whom the Watchdog talks to the backend: the Control Agent's own enrolled identity.</summary>
public sealed record AgentLink(Uri BaseAddress, string Credential, string? AgentId, string? ClientCertificateThumbprint);

public interface IAgentLinkSource
{
    /// <summary>Null when the Control Agent is not enrolled (or the file cannot be read): the feed then stays idle.</summary>
    AgentLink? Current();
}

/// <summary>
/// Reads the Control Agent's enrollment.dat (DPAPI, LocalMachine scope, same entropy as
/// CloudOrc.ControlAgent.Enrollment.EnrolledStateStore). Both services run as SYSTEM on the same machine and the
/// folder ACL is SYSTEM + Administrators, so nothing new is exposed. Re-read whenever the file changes, so a
/// renewed session credential (AgentCredentialProvider.Replace persists it) is picked up without a restart.
/// The credential is never logged.
/// </summary>
public sealed class EnrollmentAgentLinkSource(IOptions<JobsFeedOptions> options, ILogger<EnrollmentAgentLinkSource> logger) : IAgentLinkSource
{
    // Must stay identical to EnrolledStateStore.Entropy in the Control Agent.
    internal static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CloudOrc.ControlAgent.Enrollment.v1");

    private readonly Lock _sync = new();
    private DateTime _readStamp;
    private AgentLink? _cached;
    private string? _lastProblem;

    public AgentLink? Current()
    {
        var o = options.Value;
        var path = o.EnrollmentFilePath;
        lock (_sync)
        {
            try
            {
                if (!File.Exists(path))
                {
                    Problem($"Control Agent is not enrolled ({path} missing); the jobs feed stays idle.");
                    _cached = null;
                    return null;
                }

                var stamp = File.GetLastWriteTimeUtc(path);
                if (_cached is not null && stamp == _readStamp)
                {
                    return _cached;
                }

                var state = Read(path);
                _readStamp = stamp;
                _cached = state is null ? null : ToLink(state, o);
                if (_cached is null)
                {
                    Problem("No usable HTTPS backend address in the Control Agent's enrollment; the jobs feed stays idle.");
                }
                else
                {
                    _lastProblem = null;
                }

                return _cached;
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or JsonException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                Problem($"Could not read the Control Agent's enrollment ({ex.GetType().Name}); the jobs feed stays idle.");
                _cached = null;
                return null;
            }
        }
    }

    internal static EnrolledAgentState? Read(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI is Windows-only.");
        }

        var json = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.LocalMachine);
        return JsonSerializer.Deserialize<EnrolledAgentState>(json);
    }

    internal static AgentLink? ToLink(EnrolledAgentState state, JobsFeedOptions o)
    {
        if (string.IsNullOrWhiteSpace(state.Credential))
        {
            return null;
        }

        var baseAddress = ResolveBaseAddress(o.BackendUrlOverride, state.ApiBaseUrl, state.BackendUrl, o.AllowInsecureHttp);
        return baseAddress is null ? null : new AgentLink(baseAddress, state.Credential, state.AgentId, state.ClientCertificateThumbprint);
    }

    /// <summary>Same rules as CloudOrc.ControlAgent.Transport.ControlPlaneAddress.Resolve.</summary>
    internal static Uri? ResolveBaseAddress(string? configuredOverride, string? enrolledApiBaseUrl, string? webSocketUrl, bool allowInsecureHttp)
    {
        foreach (var candidate in new[] { configuredOverride, enrolledApiBaseUrl })
        {
            if (!string.IsNullOrWhiteSpace(candidate)
                && Uri.TryCreate(candidate.EndsWith('/') ? candidate : candidate + "/", UriKind.Absolute, out var explicitUri)
                && Acceptable(explicitUri, allowInsecureHttp))
            {
                return explicitUri;
            }
        }

        if (string.IsNullOrWhiteSpace(webSocketUrl) || !Uri.TryCreate(webSocketUrl, UriKind.Absolute, out var ws))
        {
            return null;
        }

        var scheme = ws.Scheme.ToLowerInvariant() switch
        {
            "wss" => Uri.UriSchemeHttps,
            "ws" => Uri.UriSchemeHttp,
            _ => null
        };
        if (scheme is null)
        {
            return null;
        }

        var derived = new UriBuilder(scheme, ws.Host, ws.IsDefaultPort ? -1 : ws.Port, "/").Uri;
        return Acceptable(derived, allowInsecureHttp) ? derived : null;
    }

    private static bool Acceptable(Uri uri, bool allowInsecureHttp) =>
        uri.Scheme == Uri.UriSchemeHttps || (allowInsecureHttp && uri.Scheme == Uri.UriSchemeHttp);

    private void Problem(string message)
    {
        if (_lastProblem != message)
        {
            _lastProblem = message;
            logger.LogWarning("{Message}", message);
        }
    }
}
