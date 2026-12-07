using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudOrc.Agent.Contracts.Tally;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>A request that passed every rule: what the gateway may send.</summary>
public sealed record ValidatedTallyRequest(
    int Port,
    byte[] Body,
    int TimeoutSec,
    int MaxResponseBytes,
    string ContentType,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    string Nonce,
    long ExpiresAt,
    string? AcceptEncoding = null);

public readonly record struct TallyValidation(ValidatedTallyRequest? Request, string? Code, string? Message)
{
    public bool Ok => Request is not null;

    public static TallyValidation Fail(string code, string message) => new(null, code, message);
}

/// <summary>Who is asking and what the agent knows, for one validation.</summary>
public sealed record TallyValidationContext(
    string ServerId,
    string CommandId,
    long NowUnixSeconds,
    Func<int, bool> IsPortAllowed,
    byte[]? HmacKey,
    bool AllowUnsignedWithKey);

/// <summary>
/// Validation of tally.http.post parameters - the rules of AGENT_TYPED_COMMAND_SPEC.md §3, in that order, first
/// failure wins. This is the .NET twin of validateTallyHttpPostParameters() in the backend
/// (integrationBridge/tally/tally.agentCommand.js); the unit tests use the same vectors. Pure except for the
/// nonce cache, so it is fully unit-testable. Nothing here touches the network.
/// </summary>
public sealed partial class TallyRequestValidator(TallyNonceCache nonces)
{
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "v", "host", "port", "bodyBase64", "sha256", "timeoutSec", "maxResponseBytes", "issuedAt", "expiresAt", "nonce",
        "contentType", "headers", "acceptEncoding", "signature"
    };

    /// <summary>Tally JSON HTTP headers: name → allowed values; order = order sent and signed (TALLY_HEADER_RULES).</summary>
    public static readonly IReadOnlyList<(string Name, Regex Rule)> HeaderRules =
    [
        ("version", VersionRule()),
        ("tallyrequest", TallyRequestRule()),
        ("type", TypeRule()),
        ("subtype", NameValueRule()),
        ("id", NameValueRule()),
        ("detailed-response", DetailedResponseRule())
    ];

    public TallyValidation Validate(JsonElement parameters, TallyValidationContext context)
    {
        // Rule 2: object, v === 1, only known keys, content type / headers from the allowlist.
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "parameters must be an object.");
        }

        foreach (var property in parameters.EnumerateObject())
        {
            if (!AllowedKeys.Contains(property.Name))
            {
                return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "parameters contain an unknown field.");
            }
        }

        if (!TryInt(parameters, "v", out var v) || v != TallyLimits.Version)
        {
            return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "Unsupported parameter version.");
        }

        var contentType = TallyContentTypes.Xml;
        var hasContentType = false;
        if (parameters.TryGetProperty("contentType", out var ct) && ct.ValueKind != JsonValueKind.Null)
        {
            if (ct.ValueKind != JsonValueKind.String || !TallyContentTypes.Allowed.Contains(ct.GetString()!, StringComparer.Ordinal))
            {
                return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "Content type is not allowed.");
            }

            contentType = ct.GetString()!;
            hasContentType = contentType.Length > 0;
        }

        List<KeyValuePair<string, string>> headers = [];
        var hasHeaders = false;
        if (parameters.TryGetProperty("headers", out var h) && h.ValueKind != JsonValueKind.Null)
        {
            if (!TryHeaders(h, out headers))
            {
                return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "A header is not allowed.");
            }

            hasHeaders = true;
        }

        // Response compression (spec §10.6): only "gzip", and only when asked. Signed when HMAC is in use.
        string? acceptEncoding = null;
        if (parameters.TryGetProperty("acceptEncoding", out var ae) && ae.ValueKind != JsonValueKind.Null)
        {
            if (ae.ValueKind != JsonValueKind.String || ae.GetString() != TallyBodyEncodings.Gzip)
            {
                return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "acceptEncoding is not allowed.");
            }

            acceptEncoding = TallyBodyEncodings.Gzip;
        }

        // Rule 3: host is exactly 127.0.0.1 - never configurable by the API.
        if (!parameters.TryGetProperty("host", out var host) || host.ValueKind != JsonValueKind.String || host.GetString() != "127.0.0.1")
        {
            return TallyValidation.Fail(TallyErrorCodes.HostNotAllowed, "Only 127.0.0.1 may be called.");
        }

        // Rule 4: port in range AND on the local Tally allowlist.
        if (!TryInt(parameters, "port", out var port) || port < TallyLimits.MinPort || port > TallyLimits.MaxPort || !context.IsPortAllowed(port))
        {
            return TallyValidation.Fail(TallyErrorCodes.PortNotAllowed, "That port is not a Tally port on this server.");
        }

        // Rule 5: strict base64, 1..64 KiB.
        if (!parameters.TryGetProperty("bodyBase64", out var b64) || b64.ValueKind != JsonValueKind.String || !Base64Rule().IsMatch(b64.GetString()!))
        {
            return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "bodyBase64 is not valid base64.");
        }

        byte[] body;
        try
        {
            body = Convert.FromBase64String(b64.GetString()!);
        }
        catch (FormatException)
        {
            return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "bodyBase64 is not valid base64.");
        }

        if (body.Length == 0 || body.Length > TallyLimits.MaxRequestBytes)
        {
            return TallyValidation.Fail(TallyErrorCodes.BodyTooLarge, "The request body is empty or too large.");
        }

        // Rule 6: sha256 = SHA-256 hex (lower case) of the decoded body.
        var sha = parameters.TryGetProperty("sha256", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "";
        if (!Sha256Rule().IsMatch(sha) || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(body)), sha, StringComparison.Ordinal))
        {
            return TallyValidation.Fail(TallyErrorCodes.Sha256Mismatch, "The body hash does not match.");
        }

        // Rule 7: timeout and response cap.
        if (!TryInt(parameters, "timeoutSec", out var timeoutSec) || timeoutSec < TallyLimits.MinTimeoutSec || timeoutSec > TallyLimits.MaxTimeoutSec)
        {
            return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "timeoutSec must be 5-300.");
        }

        if (!TryInt(parameters, "maxResponseBytes", out var maxResponseBytes) || maxResponseBytes < 1 || maxResponseBytes > TallyLimits.MaxResponseBytes)
        {
            return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "maxResponseBytes is out of range.");
        }

        // Rule 8: issue / expiry window.
        if (!TryLong(parameters, "issuedAt", out var issuedAt) || !TryLong(parameters, "expiresAt", out var expiresAt) || expiresAt <= issuedAt)
        {
            return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "issuedAt / expiresAt are invalid.");
        }

        if (context.NowUnixSeconds > expiresAt || issuedAt > context.NowUnixSeconds + TallyLimits.IssuedAtSkewSec)
        {
            return TallyValidation.Fail(TallyErrorCodes.Expired, "The request has expired.");
        }

        // Rule 9: nonce (UUID) not seen before. Recorded only after the signature check below.
        var nonce = parameters.TryGetProperty("nonce", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
        if (!NonceRule().IsMatch(nonce))
        {
            return TallyValidation.Fail(TallyErrorCodes.InvalidParameters, "nonce is invalid.");
        }

        if (nonces.Seen(nonce))
        {
            return TallyValidation.Fail(TallyErrorCodes.Replayed, "This request was already used.");
        }

        // Rule 10: per-request HMAC when the agent holds a key.
        if (context.HmacKey is { Length: > 0 } key)
        {
            var signature = parameters.TryGetProperty("signature", out var sig) && sig.ValueKind == JsonValueKind.String ? sig.GetString() : null;
            if (string.IsNullOrEmpty(signature))
            {
                if (!context.AllowUnsignedWithKey)
                {
                    return TallyValidation.Fail(TallyErrorCodes.SignatureInvalid, "The request is not signed.");
                }
            }
            else
            {
                var canonical = CanonicalSigningString(port, sha, timeoutSec, maxResponseBytes, issuedAt, expiresAt, nonce,
                    hasContentType ? contentType : null, hasHeaders ? headers : null, context, acceptEncoding);
                var expected = Encoding.ASCII.GetBytes(Base64Url(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonical))));
                var actual = Encoding.ASCII.GetBytes(signature);
                if (!CryptographicOperations.FixedTimeEquals(expected, actual))
                {
                    return TallyValidation.Fail(TallyErrorCodes.SignatureInvalid, "The request signature does not match.");
                }
            }
        }

        if (!nonces.TryAdd(nonce, expiresAt))
        {
            return TallyValidation.Fail(TallyErrorCodes.Replayed, "This request was already used.");
        }

        return new TallyValidation(
            new ValidatedTallyRequest(port, body, timeoutSec, maxResponseBytes, contentType, headers, nonce, expiresAt, acceptEncoding),
            null,
            null);
    }

    /// <summary>Exact string the API signs (canonicalSigningString in tally.agentCommand.js): fixed order, '\n'-joined.</summary>
    public static string CanonicalSigningString(
        int port,
        string sha256,
        int timeoutSec,
        int maxResponseBytes,
        long issuedAt,
        long expiresAt,
        string nonce,
        string? contentType,
        IReadOnlyList<KeyValuePair<string, string>>? headers,
        TallyValidationContext context,
        string? acceptEncoding = null)
    {
        var lines = new List<string>
        {
            $"v={TallyLimits.Version}",
            $"type={TallyCommandTypes.HttpPost}",
            $"commandId={context.CommandId}",
            $"serverId={context.ServerId}",
            "host=127.0.0.1",
            $"port={port}",
            $"sha256={sha256}",
            $"timeoutSec={timeoutSec}",
            $"maxResponseBytes={maxResponseBytes}",
            $"issuedAt={issuedAt}",
            $"expiresAt={expiresAt}",
            $"nonce={nonce}"
        };
        if (!string.IsNullOrEmpty(contentType))
        {
            lines.Add($"contentType={contentType}");
        }

        if (headers is not null)
        {
            lines.Add("headers=" + string.Join(';', headers.Select(kv => $"{kv.Key}:{kv.Value}")));
        }

        if (!string.IsNullOrEmpty(acceptEncoding))
        {
            lines.Add($"acceptEncoding={acceptEncoding}");
        }

        return string.Join('\n', lines);
    }

    /// <summary>Key from config: hex (even length) or base64; at least 32 bytes, else null (= no per-request HMAC).</summary>
    public static byte[]? ParseKey(string? raw)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            var bytes = HexRule().IsMatch(text) && text.Length % 2 == 0 ? Convert.FromHexString(text) : Convert.FromBase64String(text);
            return bytes.Length >= 32 ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool TryHeaders(JsonElement element, out List<KeyValuePair<string, string>> headers)
    {
        headers = [];
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var given = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!HeaderRules.Any(r => r.Name == property.Name) || property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                return false;
            }

            if (property.Value.ValueKind == JsonValueKind.String)
            {
                given[property.Name] = property.Value.GetString()!;
            }
        }

        foreach (var (name, rule) in HeaderRules)
        {
            if (!given.TryGetValue(name, out var value))
            {
                continue;
            }

            if (!rule.IsMatch(value))
            {
                return false;
            }

            headers.Add(new KeyValuePair<string, string>(name, value));
        }

        return true;
    }

    private static bool TryInt(JsonElement parent, string name, out int value)
    {
        value = 0;
        return parent.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out value);
    }

    private static bool TryLong(JsonElement parent, string name, out long value)
    {
        value = 0;
        return parent.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out value);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [GeneratedRegex("^[A-Za-z0-9+/]*={0,2}$")]
    private static partial Regex Base64Rule();

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Rule();

    [GeneratedRegex("^[0-9a-f-]{36}$", RegexOptions.IgnoreCase)]
    private static partial Regex NonceRule();

    [GeneratedRegex("^[0-9a-fA-F]+$")]
    private static partial Regex HexRule();

    [GeneratedRegex("^1$")]
    private static partial Regex VersionRule();

    [GeneratedRegex("^(Import|Export)$")]
    private static partial Regex TallyRequestRule();

    [GeneratedRegex("^(Data|Collection|Object|Function)$")]
    private static partial Regex TypeRule();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9 ]{0,63}$")]
    private static partial Regex NameValueRule();

    [GeneratedRegex("^(Yes|No)$")]
    private static partial Regex DetailedResponseRule();
}

/// <summary>
/// Nonces seen in the last 15 minutes (spec §3 rule 9), bounded so a flood cannot grow memory without limit.
/// The durable command inbox already de-duplicates by commandId; this stops the same request body being
/// replayed under a new commandId.
/// </summary>
public sealed class TallyNonceCache(TimeProvider time, int capacity = 50_000)
{
    public static readonly TimeSpan MinRetention = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, long> _seen = new(StringComparer.OrdinalIgnoreCase);

    public bool Seen(string nonce) => _seen.ContainsKey(nonce);

    /// <summary>Records the nonce until max(expiresAt, now + 15 min). False = it was already there.</summary>
    public bool TryAdd(string nonce, long expiresAtUnix)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        if (_seen.Count >= capacity)
        {
            Prune(now);
        }

        var keepUntil = Math.Max(expiresAtUnix, now + (long)MinRetention.TotalSeconds);
        return _seen.TryAdd(nonce, keepUntil);
    }

    public int Count => _seen.Count;

    public void Prune(long nowUnix)
    {
        foreach (var (key, until) in _seen)
        {
            if (until < nowUnix)
            {
                _seen.TryRemove(key, out _);
            }
        }
    }
}
