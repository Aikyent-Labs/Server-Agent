using CloudOrc.TallyConnector.Detection;
using CloudOrc.TallyConnector.Domain;
using CloudOrc.TallyConnector.Outbox;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudOrc.TallyConnector.Tests;

public class DetectionTests
{
    private const string Company = "c0ffee00-1111-2222-3333-444455556666";
    private static readonly IReadOnlySet<string> SalesAndReceipts = new HashSet<string> { EventTypes.SalesInvoiceCreated, EventTypes.ReceiptRecorded };

    private static TallyVoucher Voucher(string guid, long alterId, string type = "Sales", string number = "INV-1", bool cancelled = false) => new()
    {
        Guid = guid,
        AlterId = alterId,
        VoucherNumber = number,
        VoucherTypeName = type,
        PartyLedgerName = "Acme",
        Date = new DateOnly(2026, 12, 1),
        Amount = 100m,
        IsCancelled = cancelled,
    };

    private static DetectionResult Detect(IReadOnlyList<TallyVoucher> vouchers, IReadOnlyDictionary<string, long> watermarks, TestState s) =>
        VoucherDetector.Detect("conn-1", Company, vouchers, watermarks, SalesAndReceipts, _ => "98765 43210", "91", s.Time.GetUtcNow());

    [Fact]
    public void Detects_new_vouchers_above_watermark_and_advances_it()
    {
        using var s = new TestState();
        var marks = new Dictionary<string, long> { [EventTypes.SalesInvoiceCreated] = 100, [EventTypes.ReceiptRecorded] = 100 };
        var result = Detect(
        [
            Voucher("g-old", 90),
            Voucher("g-1", 101),
            Voucher("g-2", 102, "Receipt", "RC-1"),
            Voucher("g-3", 103, "Purchase"),
            Voucher("g-4", 104, cancelled: true),
        ], marks, s);

        Assert.Equal(["g-1", "g-2"], result.Events.Select(e => e.VoucherGuid));
        Assert.Equal(EventTypes.ReceiptRecorded, result.Events[1].EventType);
        Assert.Equal("+919876543210", result.Events[0].Payload.PartyMobile);
        Assert.Equal("2026-12-01", result.Events[0].Payload.VoucherDate);
        Assert.Equal($"tally:conn-1:{Company}:g-1:{EventTypes.SalesInvoiceCreated}", result.Events[0].IdempotencyKey);
        Assert.Equal(104, result.Watermarks[EventTypes.SalesInvoiceCreated]);
        Assert.Equal(104, result.Watermarks[EventTypes.ReceiptRecorded]);
    }

    [Fact]
    public void Altered_voucher_with_higher_alter_id_is_not_emitted_twice()
    {
        using var s = new TestState();
        var marks = new Dictionary<string, long> { [EventTypes.SalesInvoiceCreated] = 100, [EventTypes.ReceiptRecorded] = 100 };

        var first = Detect([Voucher("g-1", 101)], marks, s);
        var enqueued1 = s.Store.CommitDetection(Company, first.Events, first.Watermarks, awaitPdf: false, s.Time.GetUtcNow());
        Assert.Single(enqueued1);
        Assert.Equal(101, s.Store.GetWatermarks(Company)[EventTypes.SalesInvoiceCreated]);

        // The user edits and re-saves INV-1: same GUID, AlterID 150. A restart in between must not matter.
        s.Reopen();
        var second = Detect([Voucher("g-1", 150)], s.Store.GetWatermarks(Company), s);
        Assert.Single(second.Events); // candidate...
        var enqueued2 = s.Store.CommitDetection(Company, second.Events, second.Watermarks, awaitPdf: false, s.Time.GetUtcNow());
        Assert.Empty(enqueued2); // ...but already emitted
        Assert.Single(s.Store.All());
        Assert.Equal(150, s.Store.GetWatermarks(Company)[EventTypes.SalesInvoiceCreated]);
    }

    [Fact]
    public void Watermarks_are_tracked_per_event_type()
    {
        using var s = new TestState();
        // Receipts were enabled later: their watermark is higher than the sales one.
        var marks = new Dictionary<string, long> { [EventTypes.SalesInvoiceCreated] = 100, [EventTypes.ReceiptRecorded] = 200 };
        var result = Detect([Voucher("r-old", 150, "Receipt"), Voucher("s-1", 160)], marks, s);

        Assert.Equal(["s-1"], result.Events.Select(e => e.VoucherGuid));
        Assert.Equal(160, result.Watermarks[EventTypes.SalesInvoiceCreated]);
        Assert.Equal(200, result.Watermarks[EventTypes.ReceiptRecorded]); // never moves backwards
    }

    [Fact]
    public void Invalid_mobile_still_produces_event_with_null_mobile()
    {
        using var s = new TestState();
        var marks = new Dictionary<string, long> { [EventTypes.SalesInvoiceCreated] = 0, [EventTypes.ReceiptRecorded] = 0 };
        var result = VoucherDetector.Detect("conn-1", Company, [Voucher("g-1", 1)], marks, SalesAndReceipts, _ => "12345", "91", s.Time.GetUtcNow());

        Assert.Single(result.Events);
        Assert.Null(result.Events[0].Payload.PartyMobile);
        Assert.Equal("Acme", result.Events[0].Payload.PartyName);
    }

    [Fact]
    public async Task Service_baselines_on_first_run_then_emits_only_new_vouchers()
    {
        using var s = new TestState();
        var tally = new FakeTally();
        tally.Vouchers.AddRange([Voucher("old-1", 10), Voucher("old-2", 11)]);
        tally.Ledgers.Add(new TallyLedger("Acme", "Sundry Debtors", "9876543210"));
        var cache = new PartyLedgerCache(tally, s.Time, NullLogger<PartyLedgerCache>.Instance);
        var service = new DetectionService(tally, s.Store, cache, s.OptionsWrapper, s.Time, NullLogger<DetectionService>.Instance);

        var company = new TallyCompany(Company, "Acme Holdings", AltVchId: 11, AltMstId: 5);
        Assert.Equal(0, await service.ProcessCompanyAsync("conn-1", company, SalesAndReceipts, CancellationToken.None));
        Assert.Empty(s.Store.All()); // history is not sent

        tally.Vouchers.Add(Voucher("new-1", 12, number: "INV-2"));
        company = company with { AltVchId = 12 };
        Assert.Equal(1, await service.ProcessCompanyAsync("conn-1", company, SalesAndReceipts, CancellationToken.None));

        // Unchanged company alter-id: no Tally voucher request at all.
        var requests = tally.RequestedAfter.Count;
        Assert.Equal(0, await service.ProcessCompanyAsync("conn-1", company, SalesAndReceipts, CancellationToken.None));
        Assert.Equal(requests, tally.RequestedAfter.Count);

        var row = Assert.Single(s.Store.All());
        Assert.Equal("new-1", row.VoucherGuid);
        Assert.Equal(OutboxStates.Ready, row.State);
        Assert.Contains("+919876543210", row.PayloadJson);
    }
}
