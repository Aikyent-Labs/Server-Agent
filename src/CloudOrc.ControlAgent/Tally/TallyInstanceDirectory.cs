using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>What the agent last learned about one Tally port (from the inventory scan or the gateway's own ping).</summary>
public sealed record TallyPortKnowledge(DateTimeOffset At, bool Reachable, IReadOnlyCollection<string>? LoadedCompanies, bool Complete);

/// <summary>
/// Shared, in-memory view of which companies each Tally port has open. Written by the inventory watcher and by the
/// gateway's pre-request ping; read by the gateway to answer COMPANY_NOT_LOADED fast instead of waiting for a timeout.
/// </summary>
public sealed class TallyInstanceDirectory
{
    private readonly ConcurrentDictionary<int, TallyPortKnowledge> _ports = new();

    public void Update(int port, TallyPortKnowledge knowledge) => _ports[port] = knowledge;

    public TallyPortKnowledge? Get(int port) => _ports.TryGetValue(port, out var k) ? k : null;

    /// <summary>true / false when the company list of that port is known and complete; null = unknown.</summary>
    public bool? IsLoaded(int port, string company)
    {
        if (Get(port) is not { Reachable: true, Complete: true, LoadedCompanies: { } names })
        {
            return null;
        }

        return names.Any(n => SameCompany(n, company));
    }

    /// <summary>Tally compares company names case-insensitively and ignores surrounding blanks.</summary>
    public static bool SameCompany(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>Reads the company a Tally request is scoped to (SVCURRENTCOMPANY in XML, svCurrentCompany in JSON).</summary>
public static partial class TallyRequestCompany
{
    /// <summary>The company name, or null when the request is not company-scoped or cannot be read safely.</summary>
    public static string? Read(byte[] body, string contentType)
    {
        try
        {
            if (contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            {
                return FromJson(body);
            }

            return FromXml(body);
        }
        catch (Exception ex) when (ex is JsonException or XmlException or ArgumentException or RegexMatchTimeoutException or System.Text.DecoderFallbackException)
        {
            return null;
        }
    }

    private static string? FromXml(byte[] body)
    {
        var text = TallyCompanyListParser.Decode(body);
        var match = SvCurrentCompany().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var raw = match.Groups[1].Value;
        if (raw.Contains('<'))
        {
            return null; // CDATA / nested markup: do not guess
        }

        // XML entities (&amp; &#38; ...) → text.
        var name = raw.Contains('&') ? XmlUnescape(raw) : raw;
        name = name.Trim();
        return name.Length is > 0 and <= 500 ? name : null;
    }

    private static string XmlUnescape(string raw)
    {
        var doc = new XmlDocument { XmlResolver = null };
        var element = doc.CreateElement("x");
        element.InnerXml = raw;
        return element.InnerText;
    }

    private static string? FromJson(byte[] body)
    {
        using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in doc.RootElement.EnumerateObject())
        {
            if (!property.Name.Equals("static_variables", StringComparison.OrdinalIgnoreCase) || property.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in property.Value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    && string.Equals(n.GetString(), "svCurrentCompany", StringComparison.OrdinalIgnoreCase)
                    && item.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                {
                    var name = v.GetString()!.Trim();
                    return name.Length is > 0 and <= 500 ? name : null;
                }
            }
        }

        return null;
    }

    [GeneratedRegex(@"<SVCURRENTCOMPANY(?:\s[^>]*)?>(.*?)</SVCURRENTCOMPANY>", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 500)]
    private static partial Regex SvCurrentCompany();
}
