using System.Globalization;
using System.Security;

namespace CloudOrc.TallyConnector.Tally;

/// <summary>
/// Fixed TDL collection export envelopes (same shape as the CloudOrc backend's
/// integrationBridge/tally/*.xml.js builders). The only caller values that enter a request are the
/// XML-escaped company name, an integer AlterID bound and two YYYYMMDD dates - nothing becomes TDL.
/// </summary>
public static class TallyRequests
{
    /// <summary>Companies loaded in Tally with GUID and the voucher / master alter-id high-water marks.</summary>
    public static string CompanyList() => """
        <?xml version="1.0" encoding="UTF-8"?>
        <ENVELOPE>
          <HEADER>
            <VERSION>1</VERSION>
            <TALLYREQUEST>EXPORT</TALLYREQUEST>
            <TYPE>COLLECTION</TYPE>
            <ID>CloudOrcWaCompanies</ID>
          </HEADER>
          <BODY>
            <DESC>
              <STATICVARIABLES>
                <SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>
              </STATICVARIABLES>
              <TDL>
                <TDLMESSAGE>
                  <COLLECTION NAME="CloudOrcWaCompanies" ISMODIFY="No">
                    <TYPE>Company</TYPE>
                    <FETCH>Name, Guid, AltMstId, AltVchId</FETCH>
                  </COLLECTION>
                </TDLMESSAGE>
              </TDL>
            </DESC>
          </BODY>
        </ENVELOPE>
        """;

    public static readonly string VoucherFetch = string.Join(", ",
        "Guid", "AlterId", "VoucherNumber", "Date", "VoucherTypeName", "PartyLedgerName", "Amount",
        "IsCancelled", "IsOptional",
        "AllLedgerEntries.LedgerName", "AllLedgerEntries.Amount", "AllLedgerEntries.IsPartyLedger",
        "AllLedgerEntries.BillAllocations.Name", "AllLedgerEntries.BillAllocations.BillCreditPeriod",
        "AllInventoryEntries.StockItemName", "AllInventoryEntries.GSTHSNName", "AllInventoryEntries.BilledQty",
        "AllInventoryEntries.Rate", "AllInventoryEntries.Amount");

    /// <summary>
    /// Vouchers of one company with $AlterID &gt; afterAlterId inside [from, to], sorted by AlterID. The
    /// parent voucher type is computed so user-defined types (e.g. "Sales GST") map to their base type.
    /// Voucher-type filtering happens client-side.
    /// </summary>
    public static string VouchersSince(string companyName, long afterAlterId, DateOnly from, DateOnly to)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterAlterId);
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ENVELOPE>
              <HEADER>
                <VERSION>1</VERSION>
                <TALLYREQUEST>EXPORT</TALLYREQUEST>
                <TYPE>COLLECTION</TYPE>
                <ID>CloudOrcWaVouchers</ID>
              </HEADER>
              <BODY>
                <DESC>
                  <STATICVARIABLES>
                    <SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>
                    <SVCURRENTCOMPANY>{Escape(companyName)}</SVCURRENTCOMPANY>
                    <SVFROMDATE>{TallyDate(from)}</SVFROMDATE>
                    <SVTODATE>{TallyDate(to)}</SVTODATE>
                  </STATICVARIABLES>
                  <TDL>
                    <TDLMESSAGE>
                      <COLLECTION NAME="CloudOrcWaVouchers" ISMODIFY="No">
                        <TYPE>Voucher</TYPE>
                        <FETCH>{VoucherFetch}</FETCH>
                        <COMPUTE>CloudOrcParentType : $Parent:VoucherType:$VoucherTypeName</COMPUTE>
                        <FILTER>CloudOrcWaAfter</FILTER>
                        <SORT>Default : $AlterID</SORT>
                      </COLLECTION>
                      <SYSTEM TYPE="Formulae" NAME="CloudOrcWaAfter">$AlterID &gt; {afterAlterId.ToString(CultureInfo.InvariantCulture)}</SYSTEM>
                    </TDLMESSAGE>
                  </TDL>
                </DESC>
              </BODY>
            </ENVELOPE>
            """;
    }

    /// <summary>Light voucher fields for AikyDoc business records (no item lines): number, date, party, GSTIN, amount.</summary>
    public static readonly string DocVoucherFetch = string.Join(", ",
        "Guid", "AlterId", "VoucherNumber", "Date", "VoucherTypeName", "PartyLedgerName", "PartyGSTIN", "Amount",
        "IsCancelled", "IsOptional",
        "AllLedgerEntries.LedgerName", "AllLedgerEntries.Amount", "AllLedgerEntries.IsPartyLedger");

    /// <summary>
    /// AikyDoc: vouchers of one company with $AlterID &gt; afterAlterId inside [from, to], sorted by AlterID, with the
    /// party GSTIN of the voucher and - when the voucher has none - of the party ledger. Same shape as
    /// <see cref="VouchersSince"/> (tested on TallyPrime 4.1: answers in under a second, never blocks Tally).
    /// </summary>
    public static string DocVouchersSince(string companyName, long afterAlterId, DateOnly from, DateOnly to)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterAlterId);
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ENVELOPE>
              <HEADER>
                <VERSION>1</VERSION>
                <TALLYREQUEST>EXPORT</TALLYREQUEST>
                <TYPE>COLLECTION</TYPE>
                <ID>CloudOrcDocVouchers</ID>
              </HEADER>
              <BODY>
                <DESC>
                  <STATICVARIABLES>
                    <SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>
                    <SVCURRENTCOMPANY>{Escape(companyName)}</SVCURRENTCOMPANY>
                    <SVFROMDATE>{TallyDate(from)}</SVFROMDATE>
                    <SVTODATE>{TallyDate(to)}</SVTODATE>
                  </STATICVARIABLES>
                  <TDL>
                    <TDLMESSAGE>
                      <COLLECTION NAME="CloudOrcDocVouchers" ISMODIFY="No">
                        <TYPE>Voucher</TYPE>
                        <FETCH>{DocVoucherFetch}</FETCH>
                        <COMPUTE>CloudOrcParentType : $Parent:VoucherType:$VoucherTypeName</COMPUTE>
                        <COMPUTE>CloudOrcLedgerGstin : $PartyGSTIN:Ledger:$PartyLedgerName</COMPUTE>
                        <FILTER>CloudOrcDocAfter</FILTER>
                        <SORT>Default : $AlterID</SORT>
                      </COLLECTION>
                      <SYSTEM TYPE="Formulae" NAME="CloudOrcDocAfter">$AlterID &gt; {afterAlterId.ToString(CultureInfo.InvariantCulture)}</SYSTEM>
                    </TDLMESSAGE>
                  </TDL>
                </DESC>
              </BODY>
            </ENVELOPE>
            """;
    }

    /// <summary>
    /// Party ledgers (name, group, mobile / phone). <paramref name="debtorsAndCreditorsOnly"/> restricts to
    /// ledgers under Sundry Debtors / Sundry Creditors (any depth); the caller falls back to the unfiltered
    /// request when a Tally release rejects the filter formula.
    /// </summary>
    public static string PartyLedgers(string companyName, bool debtorsAndCreditorsOnly)
    {
        var filter = debtorsAndCreditorsOnly
            ? "\n                    <FILTER>CloudOrcWaIsParty</FILTER>"
            : "";
        var formula = debtorsAndCreditorsOnly
            ? "\n                  <SYSTEM TYPE=\"Formulae\" NAME=\"CloudOrcWaIsParty\">$$IsBelongsTo:$$GroupSundryDebtors OR $$IsBelongsTo:$$GroupSundryCreditors</SYSTEM>"
            : "";
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ENVELOPE>
              <HEADER>
                <VERSION>1</VERSION>
                <TALLYREQUEST>EXPORT</TALLYREQUEST>
                <TYPE>COLLECTION</TYPE>
                <ID>CloudOrcWaParties</ID>
              </HEADER>
              <BODY>
                <DESC>
                  <STATICVARIABLES>
                    <SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>
                    <SVCURRENTCOMPANY>{Escape(companyName)}</SVCURRENTCOMPANY>
                  </STATICVARIABLES>
                  <TDL>
                    <TDLMESSAGE>
                      <COLLECTION NAME="CloudOrcWaParties" ISMODIFY="No">
                        <TYPE>Ledger</TYPE>
                        <FETCH>Name, Parent, LedgerMobile, LedgerPhone</FETCH>{filter}
                      </COLLECTION>{formula}
                    </TDLMESSAGE>
                  </TDL>
                </DESC>
              </BODY>
            </ENVELOPE>
            """;
    }

    /// <summary>The report Tally prints invoices with (TallyPrime and Tally.ERP 9).</summary>
    public const string InvoicePrintReport = "Printed Invoice";

    /// <summary>
    /// Asks whether <see cref="InvoicePrintReport"/> exists: an XML data export of the report itself, which Tally
    /// answers at once with STATUS 1 (exists) or a "Could not find Report" LINEERROR. Never print through a report
    /// that is not there: an inline report that USEs a missing one leaves Tally stuck on its export screen.
    /// </summary>
    public static string InvoicePrintReportProbe(string companyName) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <ENVELOPE>
          <HEADER>
            <VERSION>1</VERSION>
            <TALLYREQUEST>Export</TALLYREQUEST>
            <TYPE>Data</TYPE>
            <ID>{InvoicePrintReport}</ID>
          </HEADER>
          <BODY>
            <DESC>
              <STATICVARIABLES>
                <SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>
                <SVCURRENTCOMPANY>{Escape(companyName)}</SVCURRENTCOMPANY>
              </STATICVARIABLES>
            </DESC>
          </BODY>
        </ENVELOPE>
        """;

    /// <summary>Tally voucher GUID: hex groups and dashes only (e.g. a4e4d7c7-18e9-4201-a403-45ddc5e126d2-00000001).</summary>
    public static bool IsVoucherGuid(string? guid) =>
        guid is { Length: >= 8 and <= 100 } && guid.All(c => char.IsAsciiHexDigit(c) || c == '-');

    /// <summary>
    /// The voucher with this GUID (Guid, MasterId, number, view): a filtered collection, so a voucher that is gone
    /// returns nothing instead of hanging Tally like a print of a missing voucher does.
    /// </summary>
    public static string VoucherByGuid(string companyName, string voucherGuid)
    {
        if (!IsVoucherGuid(voucherGuid))
        {
            throw new ArgumentException("Not a Tally voucher GUID.", nameof(voucherGuid));
        }

        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ENVELOPE>
              <HEADER>
                <VERSION>1</VERSION>
                <TALLYREQUEST>EXPORT</TALLYREQUEST>
                <TYPE>COLLECTION</TYPE>
                <ID>CloudOrcWaPrintable</ID>
              </HEADER>
              <BODY>
                <DESC>
                  <STATICVARIABLES>
                    <SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>
                    <SVCURRENTCOMPANY>{Escape(companyName)}</SVCURRENTCOMPANY>
                  </STATICVARIABLES>
                  <TDL>
                    <TDLMESSAGE>
                      <COLLECTION NAME="CloudOrcWaPrintable" ISMODIFY="No">
                        <TYPE>Voucher</TYPE>
                        <FETCH>Guid, MasterId, VoucherNumber, PersistedView, IsInvoice, IsCancelled</FETCH>
                        <FILTER>CloudOrcWaIsGuid</FILTER>
                      </COLLECTION>
                      <SYSTEM TYPE="Formulae" NAME="CloudOrcWaIsGuid">$Guid = "{voucherGuid}"</SYSTEM>
                    </TDLMESSAGE>
                  </TDL>
                </DESC>
              </BODY>
            </ENVELOPE>
            """;
    }

    /// <summary>
    /// The voucher printed with Tally's own invoice format, exported as HTML (the same layout Tally prints and
    /// exports to PDF: company print settings, terms, bank details). Only for a voucher that
    /// <see cref="VoucherByGuid"/> just found. PDF over this port is not used: it returns unreadable bytes or,
    /// with a file name, freezes Tally on "Exporting to PDF".
    /// </summary>
    public static string InvoicePrintHtml(string companyName, long masterId)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(masterId, 1);
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ENVELOPE>
              <HEADER>
                <VERSION>1</VERSION>
                <TALLYREQUEST>Export</TALLYREQUEST>
                <TYPE>Data</TYPE>
                <ID>CloudOrcWaInvoicePrint</ID>
              </HEADER>
              <BODY>
                <DESC>
                  <STATICVARIABLES>
                    <SVEXPORTFORMAT>$$SysName:HTML</SVEXPORTFORMAT>
                    <SVCURRENTCOMPANY>{Escape(companyName)}</SVCURRENTCOMPANY>
                  </STATICVARIABLES>
                  <TDL>
                    <TDLMESSAGE>
                      <REPORT NAME="CloudOrcWaInvoicePrint">
                        <USE>{InvoicePrintReport}</USE>
                        <OBJECT>Voucher : "ID:{masterId.ToString(CultureInfo.InvariantCulture)}"</OBJECT>
                      </REPORT>
                    </TDLMESSAGE>
                  </TDL>
                </DESC>
              </BODY>
            </ENVELOPE>
            """;
    }

    public static string TallyDate(DateOnly date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static string Escape(string value)
    {
        // Control characters can never be valid in a company name; strip them before escaping.
        var clean = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return SecurityElement.Escape(clean) ?? "";
    }
}
