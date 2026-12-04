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
        "AllLedgerEntries.BillAllocations.Name", "AllLedgerEntries.BillAllocations.BillCreditPeriod");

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

    public static string TallyDate(DateOnly date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static string Escape(string value)
    {
        // Control characters can never be valid in a company name; strip them before escaping.
        var clean = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return SecurityElement.Escape(clean) ?? "";
    }
}
