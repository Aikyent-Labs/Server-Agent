using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Documents;
using CloudOrc.TallyConnector.Domain;
using CloudOrc.TallyConnector.Outbox;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudOrc.TallyConnector.Tests;

/// <summary>Answers Tally requests by what they ask for; records the order. Hang = the print never answers.</summary>
internal sealed class FakeTallyTransport : ITallyTransport
{
    public const string Guid1 = "a4e4d7c7-18e9-4201-a403-45ddc5e126d2-00000001";

    public bool HasReport { get; set; } = true;
    public string? VoucherXml { get; set; } = Voucher(Guid1, 1, "INV-1", "Invoice Voucher View");
    public string PrintHtml { get; set; } = Print("INV-1");
    public bool PrintHangs { get; set; }
    public bool Unreachable { get; set; }
    public List<string> Asked { get; } = [];

    public static string Voucher(string guid, long masterId, string number, string view, bool cancelled = false) => $"""
        <ENVELOPE><HEADER><VERSION>1</VERSION><STATUS>1</STATUS></HEADER><BODY><DATA><COLLECTION>
          <VOUCHER REMOTEID="{guid}" VCHTYPE="Sales" OBJVIEW="{view}">
            <GUID>{guid}</GUID><VOUCHERNUMBER>{number}</VOUCHERNUMBER><PERSISTEDVIEW>{view}</PERSISTEDVIEW>
            <ISINVOICE>{(view.Contains("Invoice") ? "Yes" : "No")}</ISINVOICE><ISCANCELLED>{(cancelled ? "Yes" : "No")}</ISCANCELLED>
            <MASTERID TYPE="Number"> {masterId}</MASTERID>
          </VOUCHER>
        </COLLECTION></DATA></BODY></ENVELOPE>
        """;

    public static string Print(string number) =>
        $"<HTML charset=\"utf-16\"><BODY><TABLE><TR><TD>Testcompany</TD><TD>Invoice No.</TD><TD>{System.Net.WebUtility.HtmlEncode(number)}</TD></TR></TABLE></BODY></HTML>";

    public Task<string> PostAsync(string xml, CancellationToken cancellationToken)
    {
        if (Unreachable)
        {
            throw new HttpRequestException("connection refused");
        }

        if (xml.Contains("<ID>Printed Invoice</ID>"))
        {
            Asked.Add("probe");
            return Task.FromResult(HasReport
                ? "<ENVELOPE><HEADER><VERSION>1</VERSION><STATUS>1</STATUS></HEADER><BODY><DATA></DATA></BODY></ENVELOPE>"
                : "<ENVELOPE><HEADER><VERSION>1</VERSION><STATUS>0</STATUS></HEADER><BODY><DATA><LINEERROR>Could not find Report 'Printed Invoice'!</LINEERROR></DATA></BODY></ENVELOPE>");
        }

        if (xml.Contains("CloudOrcWaPrintable"))
        {
            Asked.Add("lookup");
            return Task.FromResult(VoucherXml ?? "<ENVELOPE><HEADER><VERSION>1</VERSION><STATUS>1</STATUS></HEADER><BODY><DATA><COLLECTION></COLLECTION></DATA></BODY></ENVELOPE>");
        }

        if (xml.Contains("CloudOrcWaInvoicePrint"))
        {
            Asked.Add("print");
            if (PrintHangs)
            {
                throw new TaskCanceledException("timeout");
            }

            return Task.FromResult(PrintHtml);
        }

        throw new InvalidOperationException("unexpected request");
    }
}

public class TallyInvoicePrinterTests
{
    private static (TallyInvoicePrinter Printer, FakeTallyTransport Tally, ManualTime Time) Make()
    {
        var tally = new FakeTallyTransport();
        var time = new ManualTime(new DateTimeOffset(2026, 12, 22, 6, 0, 0, TimeSpan.Zero));
        return (new TallyInvoicePrinter(tally, time, NullLogger<TallyInvoicePrinter>.Instance), tally, time);
    }

    [Fact]
    public async Task Prints_after_checking_report_and_voucher()
    {
        var (printer, tally, _) = Make();
        var r = await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None);
        Assert.Equal(InvoicePrintOutcome.Printed, r.Outcome);
        Assert.Contains("INV-1", r.Html);
        Assert.Equal(["probe", "lookup", "print"], tally.Asked);

        // The report check is remembered; the voucher is looked up before every print.
        await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None);
        Assert.Equal(["probe", "lookup", "print", "lookup", "print"], tally.Asked);
    }

    [Fact]
    public async Task Never_prints_a_voucher_that_is_gone_or_cancelled_or_not_an_invoice()
    {
        var (printer, tally, _) = Make();
        tally.VoucherXml = null;
        Assert.Equal(InvoicePrintOutcome.NotFound, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);

        tally.VoucherXml = FakeTallyTransport.Voucher(FakeTallyTransport.Guid1, 1, "INV-1", "Invoice Voucher View", cancelled: true);
        Assert.Equal(InvoicePrintOutcome.NotFound, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);

        tally.VoucherXml = FakeTallyTransport.Voucher(FakeTallyTransport.Guid1, 3, "R-1", "Accounting Voucher View");
        Assert.Equal(InvoicePrintOutcome.NotInvoice, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "R-1", CancellationToken.None)).Outcome);

        // Another voucher's GUID in the answer is not ours.
        tally.VoucherXml = FakeTallyTransport.Voucher("a4e4d7c7-18e9-4201-a403-45ddc5e126d2-00000009", 9, "INV-9", "Invoice Voucher View");
        Assert.Equal(InvoicePrintOutcome.NotFound, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);

        Assert.DoesNotContain("print", tally.Asked);
    }

    [Fact]
    public async Task No_report_means_no_print_and_is_rechecked_later()
    {
        var (printer, tally, time) = Make();
        tally.HasReport = false;
        Assert.Equal(InvoicePrintOutcome.NoReport, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);
        Assert.Equal(InvoicePrintOutcome.NoReport, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);
        Assert.Equal(["probe"], tally.Asked);

        tally.HasReport = true;
        time.Advance(TallyInvoicePrinter.ReportRecheck);
        Assert.Equal(InvoicePrintOutcome.Printed, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task A_print_without_answer_pauses_printing()
    {
        var (printer, tally, time) = Make();
        tally.PrintHangs = true;
        Assert.Equal(InvoicePrintOutcome.Paused, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);
        tally.PrintHangs = false;
        tally.Asked.Clear();
        Assert.Equal(InvoicePrintOutcome.Paused, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);
        Assert.Empty(tally.Asked); // Tally is not asked anything while paused

        time.Advance(TallyInvoicePrinter.PauseAfterHang);
        Assert.Equal(InvoicePrintOutcome.Printed, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Unreachable_tally_is_a_try_again_and_bad_guids_are_never_sent()
    {
        var (printer, tally, _) = Make();
        tally.Unreachable = true;
        Assert.Equal(InvoicePrintOutcome.TallyError, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);

        tally.Unreachable = false;
        Assert.Equal(InvoicePrintOutcome.NotFound, (await printer.PrintAsync("Testcompany", "x\" OR 1=1", "INV-1", CancellationToken.None)).Outcome);
        Assert.Equal(InvoicePrintOutcome.NotFound, (await printer.PrintAsync("Testcompany", "g-1", "INV-1", CancellationToken.None)).Outcome);
        Assert.Empty(tally.Asked);
    }

    [Fact]
    public async Task A_print_without_the_voucher_number_is_not_used()
    {
        var (printer, tally, _) = Make();
        tally.PrintHtml = FakeTallyTransport.Print("INV-2");
        Assert.Equal(InvoicePrintOutcome.Unusable, (await printer.PrintAsync("Testcompany", FakeTallyTransport.Guid1, "INV-1", CancellationToken.None)).Outcome);
    }

    [Theory]
    [InlineData("<HTML><TABLE><TR><TD>1</TD></TR></TABLE></HTML>", "1", true)]
    [InlineData("<HTML><TABLE Width=\"1\"><TR><TD>Order No.</TD></TR></TABLE></HTML>", "1", false)]
    [InlineData("<HTML><TABLE><TR><TD> A&amp;B/12 </TD></TR></TABLE></HTML>", "A&B/12", true)]
    [InlineData("\uFEFF <html><table><tr><td>INV-1</td></tr></table></html>", "INV-1", true)]
    [InlineData("<ENVELOPE><LINEERROR>x</LINEERROR></ENVELOPE>", "1", false)]
    [InlineData("<HTML><BODY>INV-1</BODY></HTML>", "INV-1", false)]
    [InlineData("", "1", false)]
    public void Usable_print(string html, string number, bool usable) =>
        Assert.Equal(usable, TallyInvoicePrinter.IsUsablePrint(html, number));
}

public class TallyPrintRequestTests
{
    [Fact]
    public void Requests_only_carry_checked_values()
    {
        var lookup = TallyRequests.VoucherByGuid("A & B Traders", FakeTallyTransport.Guid1);
        Assert.Contains($"$Guid = \"{FakeTallyTransport.Guid1}\"", lookup);
        Assert.Contains("<SVCURRENTCOMPANY>A &amp; B Traders</SVCURRENTCOMPANY>", lookup);
        Assert.Throws<ArgumentException>(() => TallyRequests.VoucherByGuid("X", "abc\"def"));

        var print = TallyRequests.InvoicePrintHtml("X", 42);
        Assert.Contains("<USE>Printed Invoice</USE>", print);
        Assert.Contains("<OBJECT>Voucher : \"ID:42\"</OBJECT>", print);
        Assert.Contains("$$SysName:HTML", print);
        Assert.Throws<ArgumentOutOfRangeException>(() => TallyRequests.InvoicePrintHtml("X", 0));

        Assert.Contains("<ID>Printed Invoice</ID>", TallyRequests.InvoicePrintReportProbe("X"));
    }

    [Fact]
    public void Parses_lookup_and_probe()
    {
        var v = TallyXmlParser.ParsePrintableVoucher(FakeTallyTransport.Voucher(FakeTallyTransport.Guid1, 7, "INV/7", "Invoice Voucher View"), FakeTallyTransport.Guid1);
        Assert.NotNull(v);
        Assert.Equal(7, v!.MasterId);
        Assert.Equal("INV/7", v.VoucherNumber);
        Assert.True(v.IsInvoiceView);
        Assert.False(v.IsCancelled);
        Assert.Null(TallyXmlParser.ParsePrintableVoucher("<ENVELOPE><BODY><DATA><COLLECTION></COLLECTION></DATA></BODY></ENVELOPE>", FakeTallyTransport.Guid1));

        Assert.True(TallyXmlParser.ParseReportExists("<ENVELOPE><HEADER><STATUS>1</STATUS></HEADER><BODY><DATA></DATA></BODY></ENVELOPE>"));
        Assert.False(TallyXmlParser.ParseReportExists("<ENVELOPE><HEADER><STATUS>0</STATUS></HEADER><BODY><DATA><LINEERROR>Could not find Report</LINEERROR></DATA></BODY></ENVELOPE>"));
    }

    [Theory]
    [InlineData("INV/12", "Invoice INV-12.html")]
    [InlineData("  ", "Invoice.html")]
    [InlineData(null, "Invoice.html")]
    [InlineData("A:B\\C", "Invoice A-B-C.html")]
    public void Print_file_name(string? number, string expected) =>
        Assert.Equal(expected, PdfAttachmentService.PrintFileName(number));
}

public class PdfAttachmentPrintTests
{
    private const string Company = "cg-1";
    private static readonly TallyCompany Testcompany = new(Company, "Testcompany", 10, 10);

    private static ServerConfig Config(bool print = true) => new()
    {
        TallyPrint = print,
        DocumentEvents = [EventTypes.SalesInvoiceCreated],
    };

    private static DetectedEvent Invoice(string guid, string number, DateTimeOffset at) => new(
        EventTypes.SalesInvoiceCreated, IdempotencyKey.For("conn-1", Company, guid, EventTypes.SalesInvoiceCreated), Company, guid, 1, at,
        new EventPayload { PartyName = "Anil", PartyMobile = "+919876543210", VoucherNumber = number, Amount = 118000m });

    private static (PdfAttachmentService Service, FakeApi Api, FakeTallyTransport Tally) Make(TestState s)
    {
        var api = new FakeApi();
        var tally = new FakeTallyTransport();
        var printer = new TallyInvoicePrinter(tally, s.Time, NullLogger<TallyInvoicePrinter>.Instance);
        var service = new PdfAttachmentService(s.Store, api, s.ActivatedRuntime(), printer, s.OptionsWrapper, NullLogger<PdfAttachmentService>.Instance);
        return (service, api, tally);
    }

    private static void Detect(TestState s, ServerConfig config, params DetectedEvent[] events) =>
        s.Store.CommitDetection(Company, events, new Dictionary<string, long>(), e => config.PrintsFor(e.EventType), s.Time.GetUtcNow());

    [Fact]
    public async Task Tally_print_is_attached_right_after_detection()
    {
        using var s = new TestState();
        var (service, api, _) = Make(s);
        Detect(s, Config(), Invoice(FakeTallyTransport.Guid1, "INV-1", s.Time.GetUtcNow()));
        Assert.Empty(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50)); // waits for its print

        await service.ProcessAsync([Testcompany], Config(), justDetected: true, CancellationToken.None);

        var ready = Assert.Single(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50));
        Assert.Equal("doc-print-1", OutboxDispatcher.ToDto(ready).Payload.DocumentRef);
        var upload = Assert.Single(api.UploadedPrints);
        Assert.Equal("Invoice INV-1.html", upload.FileName);
        Assert.Contains(">INV-1<", upload.Html);
    }

    [Fact]
    public async Task No_print_means_the_event_goes_at_once_and_CloudOrc_makes_the_pdf()
    {
        using var s = new TestState();
        var (service, api, tally) = Make(s);
        tally.VoucherXml = FakeTallyTransport.Voucher(FakeTallyTransport.Guid1, 3, "INV-1", "Accounting Voucher View");
        Detect(s, Config(), Invoice(FakeTallyTransport.Guid1, "INV-1", s.Time.GetUtcNow()));

        await service.ProcessAsync([Testcompany], Config(), justDetected: true, CancellationToken.None);

        var ready = Assert.Single(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50));
        Assert.Null(OutboxDispatcher.ToDto(ready).Payload.DocumentRef);
        Assert.Empty(api.UploadedPrints);
    }

    [Fact]
    public async Task Unreachable_tally_is_tried_once_more_then_the_event_goes()
    {
        using var s = new TestState();
        var (service, api, tally) = Make(s);
        tally.Unreachable = true;
        Detect(s, Config(), Invoice(FakeTallyTransport.Guid1, "INV-1", s.Time.GetUtcNow()));

        await service.ProcessAsync([Testcompany], Config(), justDetected: true, CancellationToken.None);
        Assert.Empty(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50));
        await service.ProcessAsync([Testcompany], Config(), justDetected: false, CancellationToken.None);
        Assert.Empty(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50)); // one miss counted

        tally.Unreachable = false;
        await service.ProcessAsync([Testcompany], Config(), justDetected: false, CancellationToken.None);
        var ready = Assert.Single(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50));
        Assert.Equal("doc-print-1", OutboxDispatcher.ToDto(ready).Payload.DocumentRef);
        Assert.Single(api.UploadedPrints);
    }

    [Fact]
    public async Task An_older_CloudOrc_that_refuses_the_print_releases_the_event()
    {
        using var s = new TestState();
        var (service, api, _) = Make(s);
        api.PrintUpload = new ApiResult<DocumentResponse>(415, null, null, "HTTP 415");
        Detect(s, Config(), Invoice(FakeTallyTransport.Guid1, "INV-1", s.Time.GetUtcNow()));

        await service.ProcessAsync([Testcompany], Config(), justDetected: true, CancellationToken.None);

        var ready = Assert.Single(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50));
        Assert.Null(OutboxDispatcher.ToDto(ready).Payload.DocumentRef);
    }

    [Fact]
    public async Task Without_print_or_folder_nothing_waits()
    {
        using var s = new TestState();
        var (service, _, _) = Make(s);
        Detect(s, Config(print: false), Invoice(FakeTallyTransport.Guid1, "INV-1", s.Time.GetUtcNow()));
        Assert.Single(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50)); // never waited

        // An event left waiting from before (printing switched off since) goes at the next pass.
        Detect(s, Config(), Invoice("a4e4d7c7-18e9-4201-a403-45ddc5e126d2-00000002", "INV-2", s.Time.GetUtcNow()));
        await service.ProcessAsync([Testcompany], Config(print: false), justDetected: false, CancellationToken.None);
        Assert.Equal(2, s.Store.ReadyBatch(s.Time.GetUtcNow(), 50).Count);
    }

    [Fact]
    public async Task With_a_folder_the_folder_gets_its_polls_and_the_print_is_the_last_try()
    {
        using var s = new TestState(o => o.PdfExportFolder = Path.Combine(Path.GetTempPath(), "tallyconnector-tests", "no-such-folder-" + Guid.NewGuid().ToString("N")));
        var (service, api, tally) = Make(s);
        Detect(s, Config(), Invoice(FakeTallyTransport.Guid1, "INV-1", s.Time.GetUtcNow()));

        await service.ProcessAsync([Testcompany], Config(), justDetected: true, CancellationToken.None);
        Assert.Empty(tally.Asked); // folder first

        await service.ProcessAsync([Testcompany], Config(), justDetected: false, CancellationToken.None);
        Assert.Empty(tally.Asked); // first poll: folder only
        Assert.Empty(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50));

        await service.ProcessAsync([Testcompany], Config(), justDetected: false, CancellationToken.None);
        var ready = Assert.Single(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50)); // last poll: Tally's print
        Assert.Equal("doc-print-1", OutboxDispatcher.ToDto(ready).Payload.DocumentRef);
        Assert.Single(api.UploadedPrints);
    }

    [Fact]
    public void Config_prints_only_when_CloudOrc_asks()
    {
        Assert.True(Config().PrintsFor(EventTypes.SalesInvoiceCreated));
        Assert.False(Config().PrintsFor(EventTypes.ReceiptRecorded));
        Assert.False(Config(print: false).PrintsFor(EventTypes.SalesInvoiceCreated));
        Assert.False(new ServerConfig { DocumentEvents = [EventTypes.SalesInvoiceCreated] }.PrintsFor(EventTypes.SalesInvoiceCreated)); // older CloudOrc: no tallyPrint
    }
}
