using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Domain;
using CloudOrc.TallyConnector.Outbox;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudOrc.TallyConnector.Tests;

public class OutboxStoreTests
{
    private const string Company = "cg-1";

    internal static DetectedEvent Event(int n, DateTimeOffset at, string? voucherNumber = null) => new(
        EventTypes.SalesInvoiceCreated,
        IdempotencyKey.For("conn-1", Company, $"g-{n}", EventTypes.SalesInvoiceCreated),
        Company,
        $"g-{n}",
        n,
        at,
        new EventPayload { PartyName = "Acme", PartyMobile = "+919876543210", VoucherNumber = voucherNumber ?? $"INV-{n}", Amount = 10m * n });

    private static void Enqueue(TestState s, params int[] ns) =>
        s.Store.CommitDetection(Company, ns.Select(n => Event(n, s.Time.GetUtcNow())).ToList(),
            new Dictionary<string, long> { [EventTypes.SalesInvoiceCreated] = ns.Max() }, awaitPdf: false, s.Time.GetUtcNow());

    [Fact]
    public void Events_survive_a_restart()
    {
        using var s = new TestState();
        Enqueue(s, 1, 2, 3);
        s.Reopen();

        var batch = s.Store.ReadyBatch(s.Time.GetUtcNow(), 50);
        Assert.Equal([1L, 2L, 3L], batch.Select(r => r.AlterId));
        Assert.Equal(3, s.Store.QueueDepth());
        Assert.Contains("\"partyMobile\":\"+919876543210\"", batch[0].PayloadJson);
    }

    [Fact]
    public void Wal_and_full_sync_are_enabled()
    {
        using var s = new TestState();
        var mode = s.Db.Run(c => { using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA journal_mode;"; return (string)cmd.ExecuteScalar()!; });
        var sync = s.Db.Run(c => { using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA synchronous;"; return Convert.ToInt32(cmd.ExecuteScalar()); });
        Assert.Equal("wal", mode);
        Assert.Equal(2, sync); // FULL
    }

    [Fact]
    public void Row_cap_drops_oldest_unsent_events()
    {
        using var s = new TestState(o => o.OutboxMaxRows = 5);
        Enqueue(s, Enumerable.Range(1, 8).ToArray());

        var rows = s.Store.All();
        Assert.Equal(5, rows.Count);
        Assert.Equal([4L, 5L, 6L, 7L, 8L], rows.Select(r => r.AlterId));
    }

    [Fact]
    public void Age_cap_drops_unsent_events_older_than_14_days_but_keeps_dedupe()
    {
        using var s = new TestState();
        Enqueue(s, 1);
        s.Time.Advance(TimeSpan.FromDays(15));
        Enqueue(s, 2);

        Assert.Equal([2L], s.Store.All().Select(r => r.AlterId));

        // The dropped event is still remembered as emitted: re-detection does not re-queue it.
        var again = s.Store.CommitDetection(Company, [Event(1, s.Time.GetUtcNow())], new Dictionary<string, long>(), false, s.Time.GetUtcNow());
        Assert.Empty(again);
    }

    [Fact]
    public void Pdf_wait_releases_after_two_misses_or_on_attach()
    {
        using var s = new TestState();
        s.Store.CommitDetection(Company, [Event(1, s.Time.GetUtcNow()), Event(2, s.Time.GetUtcNow())], new Dictionary<string, long>(), awaitPdf: true, s.Time.GetUtcNow());
        Assert.Empty(s.Store.ReadyBatch(s.Time.GetUtcNow(), 50));
        var waiting = s.Store.AwaitingPdf();
        Assert.Equal(2, waiting.Count);

        s.Store.AttachDocument(waiting[0].Seq, "doc-9");
        Assert.False(s.Store.RecordPdfMiss(waiting[1].Seq, 2));
        Assert.True(s.Store.RecordPdfMiss(waiting[1].Seq, 2));

        var ready = s.Store.ReadyBatch(s.Time.GetUtcNow(), 50);
        Assert.Equal(2, ready.Count);
        Assert.Equal("doc-9", OutboxDispatcher.ToDto(ready[0]).Payload.DocumentRef);
        Assert.Null(OutboxDispatcher.ToDto(ready[1]).Payload.DocumentRef);
    }
}

public class BackoffPolicyTests
{
    [Fact]
    public void Success_and_auth_and_reject()
    {
        Assert.Equal(DispatchAction.Success, BackoffPolicy.Decide(200, null, 3).Action);
        Assert.Equal(DispatchAction.Success, BackoffPolicy.Decide(207, null, 0).Action);
        Assert.Equal(DispatchAction.StopReactivationRequired, BackoffPolicy.Decide(401, null, 0).Action);
        Assert.Equal(DispatchAction.Reject, BackoffPolicy.Decide(400, null, 0).Action);
        Assert.Equal(DispatchAction.Reject, BackoffPolicy.Decide(422, null, 0).Action);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(408)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(504)]
    public void Offline_and_server_errors_back_off_exponentially(int status)
    {
        Assert.Equal(new DispatchDecision(DispatchAction.Retry, TimeSpan.FromSeconds(5)), BackoffPolicy.Decide(status, null, 0));
        Assert.Equal(new DispatchDecision(DispatchAction.Retry, TimeSpan.FromSeconds(40)), BackoffPolicy.Decide(status, null, 3));
        Assert.Equal(new DispatchDecision(DispatchAction.Retry, TimeSpan.FromMinutes(15)), BackoffPolicy.Decide(status, null, 20));
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public void Retry_after_is_honoured_and_clamped(int status)
    {
        Assert.Equal(TimeSpan.FromSeconds(120), BackoffPolicy.Decide(status, TimeSpan.FromSeconds(120), 0).Delay);
        Assert.Equal(TimeSpan.FromSeconds(1), BackoffPolicy.Decide(status, TimeSpan.Zero, 0).Delay);
        Assert.Equal(TimeSpan.FromHours(1), BackoffPolicy.Decide(status, TimeSpan.FromHours(5), 0).Delay);
        Assert.Equal(TimeSpan.FromSeconds(10), BackoffPolicy.Decide(status, null, 1).Delay); // no header → exponential
    }

    [Fact]
    public void Jitter_adds_at_most_20_percent()
    {
        var d = BackoffPolicy.Exponential(2, jitter: 1);
        Assert.Equal(TimeSpan.FromSeconds(24), d);
    }
}

public class OutboxDispatcherTests
{
    private static (OutboxDispatcher Dispatcher, FakeApi Api, CloudOrc.TallyConnector.State.ConnectorRuntime Runtime) Create(TestState s)
    {
        var api = new FakeApi();
        var runtime = s.ActivatedRuntime();
        var dispatcher = new OutboxDispatcher(s.Store, api, runtime, s.OptionsWrapper, s.Time, NullLogger<OutboxDispatcher>.Instance);
        return (dispatcher, api, runtime);
    }

    private static void Enqueue(TestState s, int count) =>
        s.Store.CommitDetection("cg-1", Enumerable.Range(1, count).Select(n => OutboxStoreTests.Event(n, s.Time.GetUtcNow())).ToList(),
            new Dictionary<string, long>(), false, s.Time.GetUtcNow());

    [Fact]
    public async Task Sends_batches_of_at_most_50_and_stores_server_status()
    {
        using var s = new TestState();
        var (dispatcher, api, _) = Create(s);
        Enqueue(s, 60);
        var firstKey = s.Store.All()[0].IdempotencyKey;
        api.EventResponses.Enqueue(new ApiResult<EventsResponse>(200, new EventsResponse([new EventResult(firstKey, "duplicate")]), null, null));

        var r1 = await dispatcher.RunOnceAsync(CancellationToken.None);
        var r2 = await dispatcher.RunOnceAsync(CancellationToken.None);

        Assert.Equal(50, r1.Attempted);
        Assert.Equal(10, r2.Attempted);
        Assert.Equal(50, api.SentEvents[0].Events.Count);
        Assert.Equal(0, s.Store.QueueDepth());
        Assert.Equal("duplicate", s.Store.Get(firstKey)!.ServerStatus);
        Assert.Equal("accepted", s.Store.All()[1].ServerStatus);
        Assert.Equal(OutboxStates.Sent, s.Store.All()[1].State);
    }

    [Fact]
    public async Task Offline_keeps_events_and_pauses_with_backoff()
    {
        using var s = new TestState();
        var (dispatcher, api, _) = Create(s);
        Enqueue(s, 3);
        api.EventResponses.Enqueue(new ApiResult<EventsResponse>(0, null, null, "network error"));
        api.EventResponses.Enqueue(new ApiResult<EventsResponse>(503, null, TimeSpan.FromSeconds(30), "HTTP 503"));

        var r1 = await dispatcher.RunOnceAsync(CancellationToken.None);
        Assert.Equal(DispatchAction.Retry, r1.Action);
        Assert.Equal(3, s.Store.QueueDepth());
        Assert.All(s.Store.All(), r => Assert.Equal(1, r.Attempts));

        // Paused: nothing is sent before the backoff expires.
        var skipped = await dispatcher.RunOnceAsync(CancellationToken.None);
        Assert.Equal(0, skipped.Attempted);
        Assert.Single(api.SentEvents);

        s.Time.Advance(TimeSpan.FromSeconds(7));
        var r2 = await dispatcher.RunOnceAsync(CancellationToken.None);
        Assert.Equal(DispatchAction.Retry, r2.Action);
        Assert.Equal(TimeSpan.FromSeconds(30), r2.Delay); // Retry-After wins

        s.Time.Advance(TimeSpan.FromSeconds(31));
        var r3 = await dispatcher.RunOnceAsync(CancellationToken.None);
        Assert.Equal(DispatchAction.Success, r3.Action);
        Assert.Equal(0, s.Store.QueueDepth());
    }

    [Fact]
    public async Task Unauthorized_stops_dispatch_until_reactivation()
    {
        using var s = new TestState();
        var (dispatcher, api, runtime) = Create(s);
        Enqueue(s, 2);
        api.EventResponses.Enqueue(new ApiResult<EventsResponse>(401, null, null, "HTTP 401"));

        var r1 = await dispatcher.RunOnceAsync(CancellationToken.None);
        Assert.Equal(DispatchAction.StopReactivationRequired, r1.Action);
        Assert.True(runtime.AuthInvalid);
        Assert.Null(runtime.Credential);

        var r2 = await dispatcher.RunOnceAsync(CancellationToken.None);
        Assert.Equal(0, r2.Attempted);
        Assert.Single(api.SentEvents);
        Assert.Equal(2, s.Store.QueueDepth()); // nothing lost
    }

    [Fact]
    public async Task Bad_request_rejects_batch_without_retry()
    {
        using var s = new TestState();
        var (dispatcher, api, _) = Create(s);
        Enqueue(s, 2);
        api.EventResponses.Enqueue(new ApiResult<EventsResponse>(422, null, null, "HTTP 422"));

        await dispatcher.RunOnceAsync(CancellationToken.None);

        Assert.All(s.Store.All(), r => Assert.Equal(OutboxStates.Rejected, r.State));
        Assert.All(s.Store.All(), r => Assert.Equal("http_422", r.ServerStatus));
    }
}
