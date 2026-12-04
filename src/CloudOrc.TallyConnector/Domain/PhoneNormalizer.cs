using System.Text;

namespace CloudOrc.TallyConnector.Domain;

/// <summary>
/// Tally mobile / phone text → E.164 (+&lt;country&gt;&lt;number&gt;), or null when it is not a usable
/// mobile number. Rules:
/// - only the first number of a list ("98765 43210, 98111 22222" / ";" / "/") is used;
/// - spaces, dashes, dots and brackets are ignored; any other character makes it invalid;
/// - "+CC..." and "00CC..." are international (8-15 digits after the prefix);
/// - a leading trunk "0" is dropped ("098765 43210" → 9876543210);
/// - 10 digits get the default country code; "91" + 10 digits is already international (India);
/// - for India (+91) the national number must be a mobile (10 digits starting 6-9).
/// </summary>
public static class PhoneNormalizer
{
    private static readonly char[] ListSeparators = [',', ';', '/', '|', '\n', '\r'];

    public static string? ToE164(string? raw, string defaultCountryCode = "91")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var first = raw.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (string.IsNullOrEmpty(first))
        {
            return null;
        }

        var international = false;
        var digits = new StringBuilder(first.Length);
        for (var i = 0; i < first.Length; i++)
        {
            var c = first[i];
            if (char.IsAsciiDigit(c))
            {
                digits.Append(c);
            }
            else if (c == '+' && digits.Length == 0 && !international)
            {
                international = true;
            }
            else if (c is ' ' or '-' or '.' or '(' or ')' or '\t' or ' ')
            {
                // separator
            }
            else
            {
                return null;
            }
        }

        var d = digits.ToString();
        if (!international && d.StartsWith("00", StringComparison.Ordinal))
        {
            international = true;
            d = d[2..];
        }

        var cc = new string((defaultCountryCode ?? "91").Where(char.IsAsciiDigit).ToArray());
        if (cc.Length == 0)
        {
            cc = "91";
        }

        string e164Digits;
        if (international)
        {
            e164Digits = d;
        }
        else
        {
            if (d.Length == 11 && d[0] == '0')
            {
                d = d[1..];
            }

            if (d.Length == 10)
            {
                e164Digits = cc + d;
            }
            else if (d.Length == cc.Length + 10 && d.StartsWith(cc, StringComparison.Ordinal))
            {
                e164Digits = d;
            }
            else
            {
                return null;
            }
        }

        if (e164Digits.Length is < 8 or > 15 || e164Digits[0] == '0')
        {
            return null;
        }

        // India: national significant number must be a 10-digit mobile starting 6-9.
        if (e164Digits.StartsWith("91", StringComparison.Ordinal) && (cc == "91" || international))
        {
            var national = e164Digits[2..];
            if (national.Length != 10 || national[0] < '6')
            {
                return null;
            }
        }

        return "+" + e164Digits;
    }
}

public static class PhoneMask
{
    /// <summary>Only the last 2 digits are kept for logs: "+919876543210" → "***********10".</summary>
    public static string Mask(string? phone)
    {
        if (string.IsNullOrEmpty(phone))
        {
            return "(none)";
        }

        return phone.Length <= 2 ? new string('*', phone.Length) : new string('*', phone.Length - 2) + phone[^2..];
    }
}
