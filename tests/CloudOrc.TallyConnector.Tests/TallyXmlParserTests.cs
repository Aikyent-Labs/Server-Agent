using CloudOrc.TallyConnector.Tally;

namespace CloudOrc.TallyConnector.Tests;

public class TallyXmlParserTests
{
    [Fact]
    public void Parses_sample_voucher_export_and_ignores_cmpinfo_counters()
    {
        var vouchers = TallyXmlParser.ParseVouchers(Fixtures.Read("vouchers.xml"));

        Assert.Equal(4, vouchers.Count);

        var sales = vouchers[0];
        Assert.Equal("a1b2c3d4-0001-0000-0000-000000000001-00000101", sales.Guid);
        Assert.Equal(1201, sales.AlterId);
        Assert.Equal("INV-1048", sales.VoucherNumber);
        Assert.Equal(new DateOnly(2026, 12, 1), sales.Date);
        Assert.Equal("Sales", sales.VoucherTypeName);
        Assert.Equal("Acme Traders & Co", sales.PartyLedgerName);
        Assert.Equal(11800.00m, sales.Amount);
        Assert.Equal(new DateOnly(2026, 12, 31), sales.DueDate); // 30 Days credit period
        Assert.False(sales.IsCancelled);

        var receipt = vouchers[1];
        Assert.Equal("Receipt", receipt.VoucherTypeName);
        Assert.Equal(5000.00m, receipt.Amount); // party entry only, "5,000.00" with grouping
        Assert.Null(receipt.DueDate);

        var gst = vouchers[2];
        Assert.Equal("Sales GST", gst.VoucherTypeName);
        Assert.Equal("Sales", gst.ParentTypeName);
        Assert.True(gst.IsCancelled);
        Assert.Equal(2360.00m, gst.Amount); // no ledger entries → voucher AMOUNT

        // Control-char reference and undeclared UDF: prefix did not break parsing.
        Assert.Equal("Journal", vouchers[3].VoucherTypeName);
    }

    [Fact]
    public void Invoice_mode_voucher_with_both_ledger_lists_counts_the_party_once()
    {
        // TallyPrime exports invoice-mode vouchers with the party line in ALLLEDGERENTRIES.LIST and LEDGERENTRIES.LIST.
        const string xml = """
            <ENVELOPE><BODY><DATA><COLLECTION>
              <VOUCHER VCHTYPE="Sales">
                <GUID>g-inv-1</GUID><ALTERID>7</ALTERID><VOUCHERNUMBER>1</VOUCHERNUMBER><DATE>20260401</DATE>
                <VOUCHERTYPENAME>Sales</VOUCHERTYPENAME><PARTYLEDGERNAME>Varun</PARTYLEDGERNAME>
                <ALLLEDGERENTRIES.LIST><LEDGERNAME>Varun</LEDGERNAME><ISPARTYLEDGER>Yes</ISPARTYLEDGER><AMOUNT>-54280.00</AMOUNT></ALLLEDGERENTRIES.LIST>
                <ALLLEDGERENTRIES.LIST><LEDGERNAME>CGST</LEDGERNAME><AMOUNT>4140.00</AMOUNT></ALLLEDGERENTRIES.LIST>
                <LEDGERENTRIES.LIST><LEDGERNAME>Varun</LEDGERNAME><ISPARTYLEDGER>Yes</ISPARTYLEDGER><AMOUNT>-54280.00</AMOUNT></LEDGERENTRIES.LIST>
              </VOUCHER>
            </COLLECTION></DATA></BODY></ENVELOPE>
            """;
        var v = Assert.Single(TallyXmlParser.ParseVouchers(xml));
        Assert.Equal(54280.00m, v.Amount);
        var tax = Assert.Single(v.Charges);
        Assert.Equal(new VoucherCharge("CGST", 4140.00m), tax);
    }

    [Fact]
    public void Invoice_lines_carry_item_hsn_qty_rate_and_tax_ledgers()
    {
        const string xml = """
            <ENVELOPE><BODY><DATA><COLLECTION>
              <VOUCHER VCHTYPE="Sales">
                <GUID>g-inv-2</GUID><ALTERID>8</ALTERID><VOUCHERNUMBER>2</VOUCHERNUMBER><DATE>20260401</DATE>
                <VOUCHERTYPENAME>Sales</VOUCHERTYPENAME><PARTYLEDGERNAME>Anil</PARTYLEDGERNAME>
                <ALLINVENTORYENTRIES.LIST><STOCKITEMNAME>Laptop</STOCKITEMNAME><GSTHSNNAME>012433</GSTHSNNAME>
                  <RATE TYPE="Rate">50000.00/Nos</RATE><BILLEDQTY TYPE="Quantity"> 2 Nos</BILLEDQTY><AMOUNT>100000.00</AMOUNT>
                  <ACCOUNTINGALLOCATIONS.LIST><LEDGERNAME>Sales</LEDGERNAME><AMOUNT>100000.00</AMOUNT></ACCOUNTINGALLOCATIONS.LIST>
                </ALLINVENTORYENTRIES.LIST>
                <ALLLEDGERENTRIES.LIST><LEDGERNAME>Anil</LEDGERNAME><ISPARTYLEDGER>Yes</ISPARTYLEDGER><AMOUNT>-118000.00</AMOUNT></ALLLEDGERENTRIES.LIST>
                <ALLLEDGERENTRIES.LIST><LEDGERNAME>CGST</LEDGERNAME><ISPARTYLEDGER>No</ISPARTYLEDGER><AMOUNT>9000.00</AMOUNT></ALLLEDGERENTRIES.LIST>
                <ALLLEDGERENTRIES.LIST><LEDGERNAME>SGST</LEDGERNAME><ISPARTYLEDGER>No</ISPARTYLEDGER><AMOUNT>9000.00</AMOUNT></ALLLEDGERENTRIES.LIST>
              </VOUCHER>
            </COLLECTION></DATA></BODY></ENVELOPE>
            """;
        var v = Assert.Single(TallyXmlParser.ParseVouchers(xml));
        Assert.Equal(118000.00m, v.Amount);
        var item = Assert.Single(v.Items);
        Assert.Equal(new VoucherItem("Laptop", "012433", "2 Nos", "50000.00/Nos", 100000.00m), item);
        Assert.Equal([new VoucherCharge("CGST", 9000.00m), new VoucherCharge("SGST", 9000.00m)], v.Charges);
    }

    [Fact]
    public void Parses_companies_with_alter_id_marks()
    {
        var companies = TallyXmlParser.ParseCompanies(Fixtures.Read("companies.xml"));

        Assert.Equal(2, companies.Count);
        Assert.Equal(new TallyCompany("c0ffee00-1111-2222-3333-444455556666", "Acme Holdings Pvt Ltd", 1210, 4300), companies[0]);
        Assert.Equal("Demo & Test", companies[1].Name);
        Assert.Null(companies[1].AltVchId);
    }

    [Fact]
    public void Parses_ledgers_preferring_mobile_over_phone()
    {
        var ledgers = TallyXmlParser.ParseLedgers(Fixtures.Read("ledgers.xml"));

        Assert.Equal(4, ledgers.Count);
        Assert.Equal("098765 43210", ledgers.Single(l => l.Name == "Acme Traders & Co").MobileRaw);
        Assert.Equal("+91 91234-56789", ledgers.Single(l => l.Name == "Beta Stores").MobileRaw);
        Assert.Null(ledgers.Single(l => l.Name == "Delta Co").MobileRaw);
        Assert.Equal("North Debtors", ledgers.Single(l => l.Name == "Beta Stores").Parent);
    }

    [Fact]
    public void Line_error_is_raised_as_tally_response_exception()
    {
        const string xml = "<RESPONSE>\r\n <LINEERROR>Could not find Company &apos;X&apos;</LINEERROR>\r\n</RESPONSE>";
        var ex = Assert.Throws<TallyResponseException>(() => TallyXmlParser.ParseVouchers(xml));
        Assert.Contains("Could not find Company", ex.Message);
    }

    [Fact]
    public void Utf16_response_is_decoded()
    {
        var bytes = System.Text.Encoding.Unicode.GetBytes("<ENVELOPE><A>1</A></ENVELOPE>");
        Assert.Equal("<ENVELOPE><A>1</A></ENVELOPE>", TallyHttpTransport.Decode(bytes));
    }

    [Theory]
    [InlineData("-11800.00", -11800.00)]
    [InlineData("1,180.50", 1180.50)]
    [InlineData("-100.00 USD @ 83.10/USD = -8310.00", -100.00)]
    public void Amounts_are_parsed_invariantly(string raw, double expected) =>
        Assert.Equal((decimal)expected, TallyXmlParser.ParseAmount(raw));

    [Fact]
    public void Voucher_request_contains_alter_id_filter_and_escaped_company()
    {
        var xml = TallyRequests.VouchersSince("A & B <Co>", 1200, new DateOnly(2026, 11, 4), new DateOnly(2027, 1, 4));
        Assert.Contains("<SVCURRENTCOMPANY>A &amp; B &lt;Co&gt;</SVCURRENTCOMPANY>", xml);
        Assert.Contains("$AlterID &gt; 1200", xml);
        Assert.Contains("<SVFROMDATE>20261104</SVFROMDATE>", xml);
        Assert.Contains("<SVTODATE>20270104</SVTODATE>", xml);
        System.Xml.Linq.XDocument.Parse(xml.Substring(xml.IndexOf("<ENVELOPE>", StringComparison.Ordinal))); // well-formed
    }
}
