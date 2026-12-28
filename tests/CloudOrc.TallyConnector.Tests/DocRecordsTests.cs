using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Detection;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudOrc.TallyConnector.Tests;

/// <summary>AikyDoc business records: Tally invoices / notes → /api/v1/wa-connector/doc-records.</summary>
public sealed class DocRecordsTests
{
    private static readonly ServerConfig On = new() { DocRecords = true };

    private static DocVoucher V(long alter, string type, string number, DateOnly date, decimal amount = 100m, string? gstin = null, bool cancelled = false, bool optional = false) =>
        new($"guid-{alter}", alter, number, date, type, type, "Anil", gstin, amount, cancelled, optional);

    private static (DocRecordsService Svc, FakeTally Tally, FakeApi Api) Make(TestState state)
    {
        var tally = new FakeTally();
        var api = new FakeApi();
        var svc = new DocRecordsService(tally, api, state.Store, state.ActivatedRuntime(), state.Time, NullLogger<DocRecordsService>.Instance);
        return (svc, tally, api);
    }

    [Fact]
    public void ParsesARealTallyPrimeAnswer()
    {
        var list = TallyXmlParser.ParseDocVouchers(Fixtures.Read("doc-vouchers-tallyprime41.xml"));
        Assert.Equal(9, list.Count);
        var first = list[0];
        Assert.Equal("a4e4d7c7-18e9-4201-a403-45ddc5e126d2-00000001", first.Guid);
        Assert.Equal("Sales", first.ParentTypeName);
        Assert.Equal("1", first.VoucherNumber);
        Assert.Equal("Anil", first.PartyLedgerName);
        Assert.Equal(118000m, first.Amount);
        Assert.Null(first.PartyGstin); // EDU company without GST: empty → null
        Assert.Contains(list, v => v.ParentTypeName == "Credit Note");
        Assert.Contains(list, v => v.ParentTypeName == "Receipt");
    }

    [Fact]
    public void MapsOnlyBusinessRecordTypes()
    {
        var d = new DateOnly(2026, 12, 2);
        Assert.Equal("sales_invoice", DocRecordsService.ToRecord(V(1, "Sales", "1", d))!.RecordType);
        Assert.Equal("purchase_invoice", DocRecordsService.ToRecord(V(2, "Purchase", "P-1", d))!.RecordType);
        Assert.Equal("credit_note", DocRecordsService.ToRecord(V(3, "Credit Note", "1", d))!.RecordType);
        Assert.Equal("debit_note", DocRecordsService.ToRecord(V(4, "Debit Note", "1", d))!.RecordType);
        Assert.Null(DocRecordsService.ToRecord(V(5, "Receipt", "1", d)));
        // cancelled / optional vouchers are sent as "cancelled" so CloudOrc removes them from AikySpace
        Assert.True(DocRecordsService.ToRecord(V(6, "Sales", "1", d, cancelled: true))!.Cancelled);
        Assert.True(DocRecordsService.ToRecord(V(7, "Sales", "1", d, optional: true))!.Cancelled);
        Assert.False(DocRecordsService.ToRecord(V(9, "Sales", "1", d))!.Cancelled);
        var r = DocRecordsService.ToRecord(V(8, "Sales", " INV-9 ", d, 70800m, "27AAPFU0939F1ZV"))!;
        Assert.Equal("INV-9", r.Number);
        Assert.Equal("2026-12-02", r.Date);
        Assert.Equal(70800m, r.Amount);
        Assert.Equal("27AAPFU0939F1ZV", r.PartyGstin);
    }

    [Theory]
    [InlineData(2026, 12, 22, 2025, 4, 1)]
    [InlineData(2027, 3, 31, 2025, 4, 1)]
    [InlineData(2027, 4, 1, 2026, 4, 1)]
    public void HistoryStartsAtThePreviousFinancialYear(int y, int m, int d, int fy, int fm, int fd) =>
        Assert.Equal(new DateOnly(fy, fm, fd), DocRecordsService.BackfillFrom(new DateOnly(y, m, d)));

    [Fact]
    public async Task DoesNothingWhileAikyDocIsOff()
    {
        using var state = new TestState();
        var (svc, tally, api) = Make(state);
        tally.DocVouchers.Add(V(1, "Sales", "1", new DateOnly(2026, 12, 1)));
        var company = new TallyCompany("co-1", "Testcompany", 10, 1);
        Assert.Equal(0, await svc.SyncIfDueAsync(company, new ServerConfig(), CancellationToken.None));
        Assert.Equal(0, await svc.SyncIfDueAsync(company, null, CancellationToken.None));
        Assert.Empty(tally.DocRequests);
        Assert.Empty(api.SentDocRecords);
    }

    [Fact]
    public async Task ReadsHistoryMonthByMonthThenOnlyNewVouchers()
    {
        using var state = new TestState(); // today = 2026-12-04
        var (svc, tally, api) = Make(state);
        tally.DocVouchers.Add(V(1, "Sales", "S-1", new DateOnly(2025, 4, 10)));
        tally.DocVouchers.Add(V(2, "Receipt", "R-1", new DateOnly(2025, 4, 11)));
        tally.DocVouchers.Add(V(3, "Purchase", "P-1", new DateOnly(2026, 12, 2)));
        var company = new TallyCompany("co-1", "Testcompany", 3, 1);

        // 2025-04 … 2027-01: 22 months, one per poll
        var polls = 0;
        while (state.Store.GetValue("doc_records:co-1") is null or "" && polls < 40)
        {
            await svc.SyncIfDueAsync(company, On, CancellationToken.None);
            polls++;
        }

        Assert.Equal(22, polls);
        Assert.All(tally.DocRequests, r => Assert.Equal(0, r.After));
        Assert.Equal(new DateOnly(2025, 4, 1), tally.DocRequests[0].From);
        Assert.Equal(new DateOnly(2025, 4, 30), tally.DocRequests[0].To);
        var sent = api.SentDocRecords.SelectMany(r => r.Vouchers).ToList();
        Assert.Equal(["S-1", "P-1"], sent.Select(r => r.Number));
        Assert.Equal("3", state.Store.GetValue("doc_records:co-1"));

        // nothing new: no Tally read
        tally.DocRequests.Clear();
        Assert.Equal(0, await svc.SyncIfDueAsync(company, On, CancellationToken.None));
        Assert.Empty(tally.DocRequests);

        // a new invoice (and an edited old one = new alter-id) are sent once
        tally.DocVouchers.Add(V(4, "Sales", "S-2", new DateOnly(2026, 12, 3), 500m));
        tally.DocVouchers.Add(V(5, "Sales", "S-1", new DateOnly(2025, 4, 10), 150m));
        company = company with { AltVchId = 5 };
        Assert.Equal(2, await svc.SyncIfDueAsync(company, On, CancellationToken.None));
        Assert.Equal(3, tally.DocRequests.Single().After);
        Assert.Equal("5", state.Store.GetValue("doc_records:co-1"));
    }

    [Fact]
    public async Task RefusedBatchIsReadAgainNextPoll()
    {
        using var state = new TestState();
        var (svc, tally, api) = Make(state);
        state.Store.SetValue("doc_records:co-1", "1");
        tally.DocVouchers.Add(V(2, "Sales", "S-2", new DateOnly(2026, 12, 3)));
        var company = new TallyCompany("co-1", "Testcompany", 2, 1);

        api.DocRecordsStatus = 409; // AikyDoc switched off in between
        Assert.Equal(0, await svc.SyncIfDueAsync(company, On, CancellationToken.None));
        Assert.Equal("1", state.Store.GetValue("doc_records:co-1"));

        api.DocRecordsStatus = 200;
        Assert.Equal(1, await svc.SyncIfDueAsync(company, On, CancellationToken.None));
        Assert.Equal("2", state.Store.GetValue("doc_records:co-1"));
    }

    [Fact]
    public async Task RestoredCompanyIsReadAgain()
    {
        using var state = new TestState();
        var (svc, tally, _) = Make(state);
        state.Store.SetValue("doc_records:co-1", "500");
        var company = new TallyCompany("co-1", "Testcompany", 20, 1); // alter-id went back
        await svc.SyncIfDueAsync(company, On, CancellationToken.None);
        Assert.Equal(0, tally.DocRequests.Single().After); // history read restarted
    }

    [Fact]
    public void RequestAsksForGstinAndFiltersByAlterId()
    {
        var xml = TallyRequests.DocVouchersSince("A & B", 42, new DateOnly(2025, 4, 1), new DateOnly(2025, 4, 30));
        Assert.Contains("PartyGSTIN", xml);
        Assert.Contains("$AlterID &gt; 42", xml);
        Assert.Contains("A &amp; B", xml);
        Assert.Contains("<SVFROMDATE>20250401</SVFROMDATE>", xml);
        Assert.Throws<ArgumentOutOfRangeException>(() => TallyRequests.DocVouchersSince("A", -1, default, default));
    }
}
