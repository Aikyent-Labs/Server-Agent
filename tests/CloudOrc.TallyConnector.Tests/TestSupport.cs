using CloudOrc.TallyConnector.Api;
using CloudOrc.TallyConnector.Configuration;
using CloudOrc.TallyConnector.State;
using CloudOrc.TallyConnector.Tally;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CloudOrc.TallyConnector.Tests;

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>Temp state folder + SQLite file per test; deleted on dispose.</summary>
internal sealed class TestState : IDisposable
{
    public TestState(Action<TallyConnectorOptions>? configure = null)
    {
        Directory = Path.Combine(Path.GetTempPath(), "tallyconnector-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
        Options = new TallyConnectorOptions { StateDirectory = Directory, ApiBaseUrl = "https://api.test.local" };
        configure?.Invoke(Options);
        Time = new ManualTime(new DateTimeOffset(2026, 12, 4, 6, 0, 0, TimeSpan.Zero));
        Open();
    }

    public string Directory { get; }

    public TallyConnectorOptions Options { get; }

    public ManualTime Time { get; }

    public ConnectorStateDatabase Db { get; private set; } = null!;

    public ConnectorStore Store { get; private set; } = null!;

    public void Open()
    {
        Db = new ConnectorStateDatabase(Options.DatabasePath, NullLogger.Instance, hardenDirectoryAcl: false);
        Store = new ConnectorStore(Db, Microsoft.Extensions.Options.Options.Create(Options), NullLogger<ConnectorStore>.Instance);
    }

    /// <summary>Close and re-open the database (simulates a service restart).</summary>
    public void Reopen()
    {
        Db.Dispose();
        Open();
    }

    public IOptions<TallyConnectorOptions> OptionsWrapper => Microsoft.Extensions.Options.Options.Create(Options);

    public ConnectorRuntime ActivatedRuntime(string connectorId = "conn-1", string credential = "secret-credential")
    {
        var credentials = new CredentialStore(Directory, NullLogger<CredentialStore>.Instance, hardenDirectoryAcl: false);
        credentials.Save(new ConnectorIdentity(connectorId, "Acme", Time.GetUtcNow()), credential);
        var runtime = new ConnectorRuntime(credentials, Store, NullLogger<ConnectorRuntime>.Instance);
        runtime.Refresh();
        return runtime;
    }

    public void Dispose()
    {
        Db.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

internal static class Fixtures
{
    public static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
}

internal sealed class FakeApi : ICloudOrcApi
{
    public Queue<ApiResult<EventsResponse>> EventResponses { get; } = new();
    public List<EventsRequest> SentEvents { get; } = [];
    public List<PartiesRequest> SentParties { get; } = [];
    public ApiResult<HeartbeatResponse> Heartbeat { get; set; } = new(200, new HeartbeatResponse(null), null, null);

    public Task<ApiResult<RegisterResponse>> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new ApiResult<RegisterResponse>(200, new RegisterResponse("conn-1", "cred", "Acme"), null, null));

    public Task<ApiResult<HeartbeatResponse>> HeartbeatAsync(HeartbeatRequest request, CancellationToken cancellationToken) => Task.FromResult(Heartbeat);

    public Task<ApiResult<EventsResponse>> SendEventsAsync(EventsRequest request, CancellationToken cancellationToken)
    {
        SentEvents.Add(request);
        return Task.FromResult(EventResponses.Count > 0 ? EventResponses.Dequeue() : new ApiResult<EventsResponse>(200, null, null, null));
    }

    public Task<ApiResult<object>> SendPartiesAsync(PartiesRequest request, CancellationToken cancellationToken)
    {
        SentParties.Add(request);
        return Task.FromResult(new ApiResult<object>(200, null, null, null));
    }

    public Task<ApiResult<DocumentResponse>> UploadDocumentAsync(string filePath, CancellationToken cancellationToken) =>
        Task.FromResult(new ApiResult<DocumentResponse>(200, new DocumentResponse("doc-1"), null, null));

    public List<(string Html, string FileName)> UploadedPrints { get; } = [];
    public ApiResult<DocumentResponse> PrintUpload { get; set; } = new(200, new DocumentResponse("doc-print-1"), null, null);

    public Task<ApiResult<DocumentResponse>> UploadPrintAsync(string html, string fileName, CancellationToken cancellationToken)
    {
        UploadedPrints.Add((html, fileName));
        return Task.FromResult(PrintUpload);
    }

    public List<DocRecordsRequest> SentDocRecords { get; } = [];
    public int DocRecordsStatus { get; set; } = 200;

    public Task<ApiResult<object>> SendDocRecordsAsync(DocRecordsRequest request, CancellationToken cancellationToken)
    {
        SentDocRecords.Add(request);
        return Task.FromResult(new ApiResult<object>(DocRecordsStatus, null, null, DocRecordsStatus == 200 ? null : "refused"));
    }
}

internal sealed class FakeTally : ITallyGateway
{
    public List<TallyVoucher> Vouchers { get; } = [];
    public List<TallyLedger> Ledgers { get; } = [];
    public List<long> RequestedAfter { get; } = [];

    public Task<IReadOnlyList<TallyCompany>> GetCompaniesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TallyCompany>>([]);

    public Task<IReadOnlyList<TallyVoucher>> GetVouchersSinceAsync(string companyName, long afterAlterId, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        RequestedAfter.Add(afterAlterId);
        return Task.FromResult<IReadOnlyList<TallyVoucher>>(Vouchers.Where(v => v.AlterId > afterAlterId).OrderBy(v => v.AlterId).ToList());
    }

    public Task<IReadOnlyList<TallyLedger>> GetPartyLedgersAsync(string companyName, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TallyLedger>>(Ledgers.ToList());

    public List<DocVoucher> DocVouchers { get; } = [];
    public List<(long After, DateOnly From, DateOnly To)> DocRequests { get; } = [];

    public Task<IReadOnlyList<DocVoucher>> GetDocVouchersSinceAsync(string companyName, long afterAlterId, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        DocRequests.Add((afterAlterId, from, to));
        return Task.FromResult<IReadOnlyList<DocVoucher>>(DocVouchers
            .Where(v => v.AlterId > afterAlterId && (v.Date is null || (v.Date >= from && v.Date <= to)))
            .OrderBy(v => v.AlterId).ToList());
    }
}
