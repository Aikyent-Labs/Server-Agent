using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace CloudOrc.TallyConnector.Tally;

public sealed class TallyResponseException(string message) : Exception(message);

/// <summary>
/// Parses Tally collection exports. Tally XML is not always well-formed XML: it may carry raw control
/// characters, character references to them (&amp;#4;) and the undeclared "UDF:" prefix - all of which are
/// neutralised before parsing. Element names are matched case-insensitively. Count tags inside
/// &lt;CMPINFO&gt; (e.g. &lt;VOUCHER&gt;10&lt;/VOUCHER&gt;) are ignored because only elements with child
/// elements are treated as objects.
/// </summary>
public static partial class TallyXmlParser
{
    public const int MaxResponseChars = 50_000_000;

    private static readonly string[] DateFormats = ["yyyyMMdd", "d-MMM-yyyy", "d-MMM-yy", "dd-MMM-yyyy", "yyyy-MM-dd"];

    public static XDocument Load(string xml)
    {
        if (xml.Length > MaxResponseChars)
        {
            throw new TallyResponseException("Tally response is too large.");
        }

        var cleaned = RawControlChars().Replace(xml, "");
        cleaned = ControlCharRefs().Replace(cleaned, "");
        cleaned = UdfOpen().Replace(cleaned, "<$1UDF_");
        cleaned = UdfXmlns().Replace(cleaned, "");

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            CheckCharacters = false,
            IgnoreComments = true,
        };
        try
        {
            using var reader = XmlReader.Create(new StringReader(cleaned), settings);
            return XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new TallyResponseException($"Tally returned malformed XML: {ex.Message}");
        }
    }

    /// <summary>LINEERROR text when Tally reported a request error (e.g. company not loaded, bad TDL), else null.</summary>
    public static string? ErrorText(XDocument doc)
    {
        var e = Descendants(doc.Root, "LINEERROR").Select(x => x.Value.Trim()).FirstOrDefault(s => s.Length > 0);
        return e is null ? null : Truncate(e, 300);
    }

    public static IReadOnlyList<TallyCompany> ParseCompanies(string xml)
    {
        var doc = Load(xml);
        ThrowOnError(doc);
        var list = new List<TallyCompany>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in Objects(doc, "COMPANY"))
        {
            var guid = Child(c, "GUID");
            var name = Attr(c, "NAME") ?? Child(c, "NAME");
            if (string.IsNullOrEmpty(guid) || string.IsNullOrEmpty(name) || !seen.Add(guid))
            {
                continue;
            }

            list.Add(new TallyCompany(guid, name, ParseLong(Child(c, "ALTVCHID")), ParseLong(Child(c, "ALTMSTID"))));
        }

        return list;
    }

    public static IReadOnlyList<TallyVoucher> ParseVouchers(string xml)
    {
        var doc = Load(xml);
        ThrowOnError(doc);
        var list = new List<TallyVoucher>();
        foreach (var v in Objects(doc, "VOUCHER"))
        {
            var guid = Child(v, "GUID");
            if (string.IsNullOrEmpty(guid))
            {
                continue;
            }

            var date = ParseDate(Child(v, "DATE"));
            var party = Child(v, "PARTYLEDGERNAME");
            var (amount, dueDate) = PartyAmountAndDueDate(v, party, date);
            list.Add(new TallyVoucher
            {
                Guid = guid,
                AlterId = ParseLong(Child(v, "ALTERID")) ?? 0,
                VoucherNumber = Child(v, "VOUCHERNUMBER"),
                Date = date,
                VoucherTypeName = Child(v, "VOUCHERTYPENAME") ?? Attr(v, "VCHTYPE"),
                ParentTypeName = Child(v, "CLOUDORCPARENTTYPE"),
                PartyLedgerName = party,
                Amount = amount ?? Abs(ParseAmount(Child(v, "AMOUNT"))),
                DueDate = dueDate,
                IsCancelled = IsYes(Child(v, "ISCANCELLED")),
                IsOptional = IsYes(Child(v, "ISOPTIONAL")),
                Items = InventoryItems(v),
                Charges = OtherLedgerLines(v, party),
            });
        }

        return list;
    }

    /// <summary>Answer to <see cref="TallyRequests.DocVouchersSince"/>. GSTIN: the voucher's, else the party ledger's.</summary>
    public static IReadOnlyList<DocVoucher> ParseDocVouchers(string xml)
    {
        var doc = Load(xml);
        ThrowOnError(doc);
        var list = new List<DocVoucher>();
        foreach (var v in Objects(doc, "VOUCHER"))
        {
            var guid = Child(v, "GUID");
            if (string.IsNullOrEmpty(guid))
            {
                continue;
            }

            var date = ParseDate(Child(v, "DATE"));
            var party = Child(v, "PARTYLEDGERNAME");
            var (amount, _) = PartyAmountAndDueDate(v, party, date);
            var gstin = Child(v, "PARTYGSTIN");
            if (string.IsNullOrWhiteSpace(gstin))
            {
                gstin = Child(v, "CLOUDORCLEDGERGSTIN");
            }

            list.Add(new DocVoucher(
                guid,
                ParseLong(Child(v, "ALTERID")) ?? 0,
                Child(v, "VOUCHERNUMBER"),
                date,
                Child(v, "CLOUDORCPARENTTYPE"),
                Child(v, "VOUCHERTYPENAME") ?? Attr(v, "VCHTYPE"),
                party,
                string.IsNullOrWhiteSpace(gstin) ? null : gstin.Trim().ToUpperInvariant(),
                amount ?? Abs(ParseAmount(Child(v, "AMOUNT"))),
                IsYes(Child(v, "ISCANCELLED")),
                IsYes(Child(v, "ISOPTIONAL"))));
        }

        return list;
    }

    /// <summary>Answer to <see cref="TallyRequests.VoucherByGuid"/>: the voucher with exactly this GUID, or null.</summary>
    public static PrintableVoucher? ParsePrintableVoucher(string xml, string voucherGuid)
    {
        var doc = Load(xml);
        ThrowOnError(doc);
        var matches = Objects(doc, "VOUCHER")
            .Where(v => string.Equals(Child(v, "GUID"), voucherGuid, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count != 1)
        {
            return null;
        }

        var v = matches[0];
        var view = Child(v, "PERSISTEDVIEW") ?? Attr(v, "OBJVIEW");
        return new PrintableVoucher(
            voucherGuid,
            ParseLong(Child(v, "MASTERID")) ?? 0,
            Child(v, "VOUCHERNUMBER"),
            IsYes(Child(v, "ISINVOICE")) || (view?.Contains("Invoice", StringComparison.OrdinalIgnoreCase) ?? false),
            IsYes(Child(v, "ISCANCELLED")));
    }

    /// <summary>Answer to <see cref="TallyRequests.InvoicePrintReportProbe"/>: true when Tally has the report.</summary>
    public static bool ParseReportExists(string xml)
    {
        var doc = Load(xml);
        if (ErrorText(doc) is not null)
        {
            return false;
        }

        var status = Descendants(doc.Root, "STATUS").Select(s => s.Value.Trim()).FirstOrDefault();
        return status == "1";
    }

    public static IReadOnlyList<TallyLedger> ParseLedgers(string xml)
    {
        var doc = Load(xml);
        ThrowOnError(doc);
        var list = new List<TallyLedger>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in Objects(doc, "LEDGER"))
        {
            var name = Attr(l, "NAME") ?? Child(l, "NAME");
            if (string.IsNullOrEmpty(name) || !seen.Add(name))
            {
                continue;
            }

            list.Add(new TallyLedger(name, Child(l, "PARENT"), LedgerMobile(l)));
        }

        return list;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Mobile first (LEDGERMOBILE; LEDMOBILE / MOBILENUMBER on some releases / mailing-detail lists), then the
    /// phone number as a fallback (it may still be a mobile).
    /// </summary>
    private static string? LedgerMobile(XElement ledger)
    {
        foreach (var tag in new[] { "LEDGERMOBILE", "LEDMOBILE", "MOBILENUMBER", "LEDGERPHONE", "LEDPHONE", "PHONENUMBER" })
        {
            var value = Descendants(ledger, tag).Select(x => x.Value.Trim()).FirstOrDefault(s => s.Length > 0);
            if (value is not null)
            {
                return Truncate(value, 100);
            }
        }

        return null;
    }

    private static (decimal? Amount, DateOnly? DueDate) PartyAmountAndDueDate(XElement voucher, string? partyName, DateOnly? voucherDate)
    {
        // Tally exports an invoice-mode voucher's ledger lines TWICE: under ALLLEDGERENTRIES.LIST and again under
        // LEDGERENTRIES.LIST. Summing both doubled the party amount (₹54,280 was sent as ₹1,08,560). Use one list:
        // ALLLEDGERENTRIES when present (it is the complete one), else LEDGERENTRIES.
        var all = voucher.Elements().Where(e => NameIs(e, "ALLLEDGERENTRIES.LIST")).ToList();
        var entries = all.Count > 0 ? all : voucher.Elements().Where(e => NameIs(e, "LEDGERENTRIES.LIST")).ToList();
        decimal? sum = null;
        DateOnly? due = null;
        foreach (var entry in entries)
        {
            var ledger = Child(entry, "LEDGERNAME");
            var isParty = IsYes(Child(entry, "ISPARTYLEDGER")) ||
                          (partyName is not null && string.Equals(ledger, partyName, StringComparison.OrdinalIgnoreCase));
            if (!isParty)
            {
                continue;
            }

            var amount = ParseAmount(Child(entry, "AMOUNT"));
            if (amount is not null)
            {
                sum = (sum ?? 0) + amount.Value;
            }

            if (due is null)
            {
                foreach (var bill in entry.Elements().Where(e => NameIs(e, "BILLALLOCATIONS.LIST")))
                {
                    var period = bill.Elements().FirstOrDefault(e => NameIs(e, "BILLCREDITPERIOD"));
                    due = DueDateFrom(period, voucherDate);
                    if (due is not null)
                    {
                        break;
                    }
                }
            }
        }

        return (Abs(sum), due);
    }

    /// <summary>Stock lines of an invoice-mode voucher (ALLINVENTORYENTRIES.LIST), amounts as positive numbers.</summary>
    private static IReadOnlyList<VoucherItem> InventoryItems(XElement voucher) =>
        voucher.Elements()
            .Where(e => NameIs(e, "ALLINVENTORYENTRIES.LIST") || NameIs(e, "INVENTORYENTRIES.LIST"))
            .Select(e => new VoucherItem(
                Child(e, "STOCKITEMNAME") ?? "",
                Blank(Child(e, "GSTHSNNAME")),
                Blank(Child(e, "BILLEDQTY")) ?? Blank(Child(e, "ACTUALQTY")),
                Blank(Child(e, "RATE")),
                Abs(ParseAmount(Child(e, "AMOUNT")))))
            .Where(i => i.Name.Length > 0)
            .GroupBy(i => i.Name + "|" + i.Amount) // the same list can come twice (ALL… and plain)
            .Select(g => g.First())
            .ToList();

    /// <summary>Ledger lines other than the party (one list, like the party amount), amounts as positive numbers.</summary>
    private static IReadOnlyList<VoucherCharge> OtherLedgerLines(XElement voucher, string? partyName)
    {
        var all = voucher.Elements().Where(e => NameIs(e, "ALLLEDGERENTRIES.LIST")).ToList();
        var entries = all.Count > 0 ? all : voucher.Elements().Where(e => NameIs(e, "LEDGERENTRIES.LIST")).ToList();
        var list = new List<VoucherCharge>();
        foreach (var entry in entries)
        {
            var ledger = Child(entry, "LEDGERNAME");
            if (string.IsNullOrWhiteSpace(ledger) || IsYes(Child(entry, "ISPARTYLEDGER")) ||
                (partyName is not null && string.Equals(ledger, partyName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var amount = ParseAmount(Child(entry, "AMOUNT"));
            if (amount is null or 0)
            {
                continue;
            }

            list.Add(new VoucherCharge(ledger, Math.Abs(amount.Value)));
        }

        return list;
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    /// <summary>BILLCREDITPERIOD: "30 Days" (relative to the voucher date) or an absolute date, as text or P="…".</summary>
    internal static DateOnly? DueDateFrom(XElement? period, DateOnly? voucherDate)
    {
        if (period is null)
        {
            return null;
        }

        foreach (var candidate in new[] { period.Value.Trim(), Attr(period, "P") })
        {
            if (string.IsNullOrEmpty(candidate))
            {
                continue;
            }

            var days = DaysPattern().Match(candidate);
            if (days.Success && voucherDate is not null && int.TryParse(days.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 3650)
            {
                return voucherDate.Value.AddDays(n);
            }

            var date = ParseDate(candidate);
            if (date is not null)
            {
                return date;
            }
        }

        return null;
    }

    private static void ThrowOnError(XDocument doc)
    {
        var error = ErrorText(doc);
        if (error is not null)
        {
            throw new TallyResponseException($"Tally error: {error}");
        }
    }

    /// <summary>Elements with the given name that have child elements (real objects, not CMPINFO counters).</summary>
    private static IEnumerable<XElement> Objects(XDocument doc, string name) =>
        Descendants(doc.Root, name).Where(e => e.HasElements);

    private static IEnumerable<XElement> Descendants(XElement? root, string name) =>
        root is null ? [] : root.DescendantsAndSelf().Where(e => NameIs(e, name));

    private static bool NameIs(XElement e, string name) =>
        string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase);

    private static string? Child(XElement parent, string name)
    {
        var e = parent.Elements().FirstOrDefault(x => NameIs(x, name));
        var v = e?.Value.Trim();
        return string.IsNullOrEmpty(v) ? null : Truncate(v, 500);
    }

    private static string? Attr(XElement e, string name)
    {
        var a = e.Attributes().FirstOrDefault(x => string.Equals(x.Name.LocalName, name, StringComparison.OrdinalIgnoreCase));
        var v = a?.Value.Trim();
        return string.IsNullOrEmpty(v) ? null : Truncate(v, 500);
    }

    private static bool IsYes(string? v) => string.Equals(v, "Yes", StringComparison.OrdinalIgnoreCase);

    private static long? ParseLong(string? v) =>
        long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : null;

    internal static DateOnly? ParseDate(string? v) =>
        v is not null && DateOnly.TryParseExact(v.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>"-1180.00", "1,180.00", "-100.00 USD @ ..." → the leading signed decimal.</summary>
    internal static decimal? ParseAmount(string? v)
    {
        if (string.IsNullOrWhiteSpace(v))
        {
            return null;
        }

        var m = AmountPattern().Match(v);
        return m.Success && decimal.TryParse(m.Value.Replace(",", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d)
            ? d
            : null;
    }

    private static decimal? Abs(decimal? v) => v is null ? null : Math.Abs(v.Value);

    private static string Truncate(string v, int max) => v.Length <= max ? v : v[..max];

    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1F]")]
    private static partial Regex RawControlChars();

    [GeneratedRegex(@"&#(?:x0*[0-8bBcCeEfF]|x0*1[0-9a-fA-F]|0*(?:[0-8]|1[124-9]|2[0-9]|3[01]));")]
    private static partial Regex ControlCharRefs();

    [GeneratedRegex(@"<(/?)UDF:")]
    private static partial Regex UdfOpen();

    [GeneratedRegex(@"\s+xmlns:UDF=""[^""]*""")]
    private static partial Regex UdfXmlns();

    [GeneratedRegex(@"^\s*(\d+)\s*Days?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DaysPattern();

    [GeneratedRegex(@"^\s*-?\s*[\d,]*\.?\d+")]
    private static partial Regex AmountPattern();
}
