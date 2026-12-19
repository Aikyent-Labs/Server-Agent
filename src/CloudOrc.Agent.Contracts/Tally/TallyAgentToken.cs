using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CloudOrc.Agent.Contracts.Tally;

/// <summary>Where the CloudOrc Tally Agent runs: a customer's own PC, or a CloudOrc server (Server Agent).</summary>
public static class TallyAgentTokenModes
{
    public const string Local = "local";
    public const string Server = "server";
}

/// <summary>The contents of a Tally Agent token.</summary>
public sealed record TallyAgentTokenData(string TokenId, string Secret, string ApiBase, string Mode)
{
    public bool IsLocal => Mode == TallyAgentTokenModes.Local;

    public bool IsServer => Mode == TallyAgentTokenModes.Server;
}

/// <summary>
/// Tally Agent token (Aiky Fusion §12 agent onboarding): the ONE string the installer / tray / command line asks for.
/// <c>CLT1.&lt;base64url(JSON {"v":1,"t":tokenId,"s":secret,"a":apiBase,"m":"local"|"server"})&gt;.&lt;check&gt;</c>,
/// check = first 8 hex characters of SHA-256 over the payload part. Built by the CloudOrc backend
/// (integrationBridge/tally/tally.agentToken.js) - keep both in step. The token never expires; it binds to the first
/// system that uses it (the backend refuses it on any other) and reconnects that same system.
/// </summary>
public static class TallyAgentToken
{
    public const string Prefix = "CLT1.";

    public static bool LooksLikeToken(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static bool TryParse(string? text, out TallyAgentTokenData? data, out string? error) =>
        TryParse(text, allowInsecureHttp: false, out data, out error);

    /// <param name="allowInsecureHttp">Development only: accept an http:// address inside the token.</param>
    public static bool TryParse(string? text, bool allowInsecureHttp, out TallyAgentTokenData? data, out string? error)
    {
        data = null;
        error = null;
        if (!LooksLikeToken(text))
        {
            error = "This is not a CloudOrc Tally token. Copy the token from the CloudOrc portal; it starts with CLT1.";
            return false;
        }

        var parts = text!.Trim()[Prefix.Length..].Split('.');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length != 8)
        {
            error = "The Tally token is incomplete. Copy it again from the CloudOrc portal.";
            return false;
        }

        if (!string.Equals(Check(parts[0]), parts[1], StringComparison.OrdinalIgnoreCase))
        {
            error = "The Tally token is damaged. Copy it again from the CloudOrc portal.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(FromBase64Url(parts[0]));
            var root = doc.RootElement;
            var version = root.TryGetProperty("v", out var v) && v.TryGetInt32(out var vi) ? vi : 0;
            var id = Text(root, "t");
            var secret = Text(root, "s");
            var apiBase = Text(root, "a");
            var mode = Text(root, "m");
            if (version != 1 || !Guid.TryParse(id, out _) || string.IsNullOrWhiteSpace(secret) || secret.Length < 32
                || (mode != TallyAgentTokenModes.Local && mode != TallyAgentTokenModes.Server))
            {
                error = "The Tally token could not be read. Copy it again from the CloudOrc portal.";
                return false;
            }

            if (!Uri.TryCreate(apiBase, UriKind.Absolute, out var uri)
                || !(uri.Scheme == Uri.UriSchemeHttps || (allowInsecureHttp && uri.Scheme == Uri.UriSchemeHttp)))
            {
                error = "The Tally token does not contain a valid https CloudOrc address.";
                return false;
            }

            data = new TallyAgentTokenData(id!.ToLowerInvariant(), secret!, apiBase!.TrimEnd('/'), mode!);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            error = "The Tally token could not be read. Copy it again from the CloudOrc portal.";
            return false;
        }
    }

    /// <summary>Builds a token (tests; the CloudOrc backend builds the real ones).</summary>
    public static string Create(string tokenId, string secret, string apiBase, string mode)
    {
        var json = JsonSerializer.Serialize(new { v = 1, t = tokenId, s = secret, a = apiBase.TrimEnd('/'), m = mode });
        var payload = ToBase64Url(Encoding.UTF8.GetBytes(json));
        return $"{Prefix}{payload}.{Check(payload)}";
    }

    /// <summary>"Wrong mode" text for the installer / tray (the token says server, the user chose Local PC, or back).</summary>
    public static string WrongModeMessage(string tokenMode) => tokenMode == TallyAgentTokenModes.Server
        ? "This token is for a CloudOrc server. On this PC use a Local PC token, or choose \"On this CloudOrc server\"."
        : "This token is for a Local PC. On a CloudOrc server use a CloudOrc Server token from the portal.";

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static string Check(string payload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(payload)))[..8].ToLowerInvariant();

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        s += (s.Length % 4) switch { 2 => "==", 3 => "=", _ => string.Empty };
        return Convert.FromBase64String(s);
    }
}
