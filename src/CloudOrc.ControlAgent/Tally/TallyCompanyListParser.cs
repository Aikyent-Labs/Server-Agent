using System.Net;
using System.Text;
using CloudOrc.Agent.Contracts.Tally;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>
/// The CloudOrcLoadedCompanies request and its parser - the .NET twin of buildCompanyListRequestXml /
/// parseCompanyListResponse in backend integrationBridge/tally/tally.xml.js. A linear IndexOf scan (no XML DOM,
/// no DTD, no regex over the whole answer): Tally output is not always well-formed XML, and a hostile or huge
/// answer can never stall or blow up the agent.
/// </summary>
public static class TallyCompanyListParser
{
    public const int MaxCompanies = 200;
    public const int MaxFieldChars = 500;

    public const string RequestXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <ENVELOPE>
          <HEADER>
            <VERSION>1</VERSION>
            <TALLYREQUEST>EXPORT</TALLYREQUEST>
            <TYPE>COLLECTION</TYPE>
            <ID>CloudOrcLoadedCompanies</ID>
          </HEADER>
          <BODY>
            <DESC>
              <STATICVARIABLES>
                <SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>
              </STATICVARIABLES>
              <TDL>
                <TDLMESSAGE>
                  <COLLECTION NAME="CloudOrcLoadedCompanies" ISMODIFY="No">
                    <TYPE>Company</TYPE>
                    <FETCH>Name, Guid, StartingFrom, BooksFrom, AltMstId, AltVchId</FETCH>
                  </COLLECTION>
                </TDLMESSAGE>
              </TDL>
            </DESC>
          </BODY>
        </ENVELOPE>
        """;

    public static byte[] RequestBytes { get; } = Encoding.UTF8.GetBytes(RequestXml);

    public sealed record ParseResult(IReadOnlyList<TallyInventoryCompany> Companies, bool Capped, string? Error);

    /// <summary>Tally answers UTF-8, or UTF-16 LE with a BOM on some builds.</summary>
    public static string Decode(byte[] body)
    {
        if (body.Length >= 2 && body[0] == 0xFF && body[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(body, 2, body.Length - 2);
        }

        if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(body, 3, body.Length - 3);
        }

        return Encoding.UTF8.GetString(body);
    }

    public static ParseResult Parse(string xml)
    {
        var text = xml ?? string.Empty;
        var companies = new List<TallyInventoryCompany>();
        var capped = false;
        var pos = 0;
        while (true)
        {
            var open = text.IndexOf("<COMPANY", pos, StringComparison.OrdinalIgnoreCase);
            if (open < 0)
            {
                break;
            }

            var tagEnd = text.IndexOf('>', open);
            if (tagEnd < 0)
            {
                break;
            }

            // '<COMPANY' must be the whole tag name (not <COMPANYNAME>).
            var after = open + 8 < text.Length ? text[open + 8] : '\0';
            if (after is not ('>' or ' ' or '\t' or '\n' or '\r' or '/'))
            {
                pos = open + 8;
                continue;
            }

            var close = text.IndexOf("</COMPANY>", tagEnd, StringComparison.OrdinalIgnoreCase);
            if (close < 0)
            {
                break;
            }

            if (companies.Count >= MaxCompanies)
            {
                capped = true;
                break;
            }

            var attrs = text[(open + 8)..tagEnd];
            var body = text[(tagEnd + 1)..close];
            pos = close + 10;
            var name = Clean(TagValue(body, "NAME") ?? AttrValue(attrs, "NAME"));
            if (name is null)
            {
                continue;
            }

            companies.Add(new TallyInventoryCompany
            {
                Name = name,
                Guid = Clean(TagValue(body, "GUID")),
                StartingFrom = Clean(TagValue(body, "STARTINGFROM")),
                BooksFrom = Clean(TagValue(body, "BOOKSFROM")),
                AltMstId = PositiveLong(TagValue(body, "ALTMSTID")),
                AltVchId = PositiveLong(TagValue(body, "ALTVCHID"))
            });
        }

        return new ParseResult(companies, capped, ErrorText(text));
    }

    /// <summary>Tally answers HTTP 200 with &lt;LINEERROR&gt; / &lt;ERRORS&gt; on failure.</summary>
    public static string? ErrorText(string text)
    {
        var line = Clean(TagValue(text, "LINEERROR"));
        if (line is not null)
        {
            return line;
        }

        return PositiveLong(TagValue(text, "ERRORS")) is { } n ? $"Tally reported {n} error(s)" : null;
    }

    /// <summary>Inner text of the first &lt;TAG&gt; or &lt;TAG attr…&gt; (exact tag name), else null.</summary>
    public static string? TagValue(string text, string tag)
    {
        var pos = 0;
        while (true)
        {
            var open = text.IndexOf("<" + tag, pos, StringComparison.OrdinalIgnoreCase);
            if (open < 0)
            {
                return null;
            }

            var next = open + 1 + tag.Length;
            var c = next < text.Length ? text[next] : '\0';
            if (c is not ('>' or ' ' or '\t' or '\n' or '\r'))
            {
                pos = next;
                continue;
            }

            var tagEnd = text.IndexOf('>', next);
            if (tagEnd < 0)
            {
                return null;
            }

            if (text[tagEnd - 1] == '/')
            {
                return string.Empty;
            }

            var close = text.IndexOf("</" + tag + ">", tagEnd, StringComparison.OrdinalIgnoreCase);
            return close < 0 ? null : text[(tagEnd + 1)..close];
        }
    }

    private static string? AttrValue(string attrs, string name)
    {
        var key = name + "=\"";
        var i = attrs.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        // Whole attribute name only (RESERVEDNAME="" must not match NAME=).
        while (i > 0 && !char.IsWhiteSpace(attrs[i - 1]))
        {
            i = attrs.IndexOf(key, i + key.Length, StringComparison.OrdinalIgnoreCase);
        }

        if (i < 0)
        {
            return null;
        }

        var start = i + key.Length;
        var end = attrs.IndexOf('"', start);
        return end < 0 || end - start > MaxFieldChars ? null : attrs[start..end];
    }

    private static string? Clean(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var decoded = WebUtility.HtmlDecode(value).Trim();
        var sb = new StringBuilder(Math.Min(decoded.Length, MaxFieldChars));
        foreach (var ch in decoded)
        {
            if (sb.Length >= MaxFieldChars)
            {
                break;
            }

            if (!char.IsControl(ch))
            {
                sb.Append(ch);
            }
        }

        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }

    private static long? PositiveLong(string? value) =>
        long.TryParse(value?.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
}
