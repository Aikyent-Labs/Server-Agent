using System.Text.Json;
using CloudOrc.Agent.Contracts.Protocol;
using CloudOrc.Agent.Contracts.Sync;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CloudOrc.ControlAgent.Tests.Sync;

/// <summary>AikyDoc Phase 1: sync.estimate (§04A Bulk UX / SV-10).</summary>
public sealed class SyncEstimatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cloudorc-estimate-" + Guid.NewGuid().ToString("N"));

    public SyncEstimatorTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "April"));
        Directory.CreateDirectory(Path.Combine(_root, "May"));
        Directory.CreateDirectory(Path.Combine(_root, "Logs"));
        File.WriteAllText(Path.Combine(_root, "April", "invoice_445.pdf"), new string('a', 1000));
        File.WriteAllText(Path.Combine(_root, "May", "invoice_445.pdf"), new string('b', 1000)); // same name + size = possible copy
        File.WriteAllText(Path.Combine(_root, "May", "ledger.xlsx"), new string('c', 5000));
        File.WriteAllText(Path.Combine(_root, "notes.txt"), "hi");
        File.WriteAllText(Path.Combine(_root, "Logs", "app.log"), "excluded");
        File.WriteAllText(Path.Combine(_root, "~$draft.docx"), "office lock file"); // built-in skip
    }

    [Fact]
    public void CountsFilesBytesFoldersAndSkips()
    {
        var r = SyncEstimator.Estimate(_root, new SyncGlob(["*.log"]), null, null, TimeSpan.FromSeconds(20), CancellationToken.None);
        Assert.Equal(4, r.Files);
        Assert.Equal(1000 + 1000 + 5000 + 2, r.Bytes);
        Assert.Equal(3, r.Folders);
        Assert.Equal(2, r.Skipped); // app.log (exclude) + ~$draft.docx (built-in)
        Assert.Equal(r.Files, r.ToUploadFiles);
        Assert.Equal(r.Bytes, r.ToUploadBytes);
        Assert.False(r.Truncated);
    }

    [Fact]
    public void ReportsPossibleDuplicates_LargestFirst_AndExtensions()
    {
        var r = SyncEstimator.Estimate(_root, new SyncGlob(["*.log"]), null, null, TimeSpan.FromSeconds(20), CancellationToken.None);
        Assert.Equal(1, r.PossibleDuplicateFiles);
        Assert.Equal(1000, r.PossibleDuplicateBytes);
        var group = Assert.Single(r.DuplicateExamples);
        Assert.Equal("invoice_445.pdf", group.Name);
        Assert.Equal(2, group.Copies);
        Assert.Equal(["April/invoice_445.pdf", "May/invoice_445.pdf"], group.Paths);

        Assert.Equal("May/ledger.xlsx", r.Largest[0].Path);
        Assert.Equal(4, r.Largest.Count);
        Assert.Equal(".xlsx", r.Extensions[0].Extension);
        Assert.Equal(2, r.Extensions.Single(e => e.Extension == ".pdf").Files);
    }

    [Fact]
    public void AlreadySyncedAndTooLarge_AreTakenOutOfTheUpload()
    {
        var ledger = new FileInfo(Path.Combine(_root, "May", "ledger.xlsx"));
        var notes = new FileInfo(Path.Combine(_root, "notes.txt"));
        var cache = new Dictionary<string, SyncFileRecord>
        {
            [SyncStore.KeyOf("notes.txt")] = new("notes.txt", notes.Length, notes.LastWriteTimeUtc.Ticks, new string('a', 64), SyncFileStates.Synced, 0),
            // same path but older content: NOT counted as synced
            [SyncStore.KeyOf("April/invoice_445.pdf")] = new("April/invoice_445.pdf", 999, 1, new string('a', 64), SyncFileStates.Synced, 0)
        };

        var r = SyncEstimator.Estimate(_root, new SyncGlob(["*.log"]), cache, maxFileBytes: 4000, TimeSpan.FromSeconds(20), CancellationToken.None);
        Assert.Equal(1, r.AlreadySyncedFiles);
        Assert.Equal(2, r.AlreadySyncedBytes);
        Assert.Equal(1, r.TooLargeFiles);
        Assert.Equal(ledger.Length, r.TooLargeBytes);
        Assert.Equal(2, r.ToUploadFiles);
        Assert.Equal(2000, r.ToUploadBytes);
    }

    [Fact]
    public void ZeroBudget_IsReportedAsTruncated()
    {
        var r = SyncEstimator.Estimate(_root, new SyncGlob([]), null, null, TimeSpan.Zero, CancellationToken.None);
        Assert.True(r.Truncated);
    }

    [Fact]
    public async Task Handler_RejectsSystemFolders_AndMissingFolders_AndReturnsData()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cloudorc-estimate-db-" + Guid.NewGuid().ToString("N"));
        using var db = new SyncDatabase(Path.Combine(dir, "sync.db"), NullLogger<SyncDatabase>.Instance);
        var handler = new SyncEstimateHandler(new SyncStore(db), Options.Create(new ControlAgentOptions { DataDirectory = Path.Combine(dir, "agent") }));

        var system = await handler.HandleAsync(Context(new SyncEstimateParameters { Path = @"C:\Windows\System32" }), CancellationToken.None);
        Assert.False(system.Accepted);
        Assert.Equal(SyncReasonCodes.PathNotAllowed, system.ReasonCode);

        // %TEMP% lives under AppData, which the sync path policy (rightly) refuses: use a folder next to the test binaries
        var allowedRoot = Path.Combine(AppContext.BaseDirectory, "estimate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(allowedRoot, "May"));
        File.WriteAllText(Path.Combine(allowedRoot, "May", "invoice.pdf"), "pdf");
        File.WriteAllText(Path.Combine(allowedRoot, "invoice.pdf"), "pdf");

        var appData = await handler.HandleAsync(Context(new SyncEstimateParameters { Path = _root }), CancellationToken.None);
        Assert.False(appData.Accepted);
        Assert.Equal(SyncReasonCodes.PathNotAllowed, appData.ReasonCode);

        var missing = await handler.HandleAsync(Context(new SyncEstimateParameters { Path = Path.Combine(allowedRoot, "nope") }), CancellationToken.None);
        Assert.False(missing.Accepted);
        Assert.Equal(SyncReasonCodes.RootMissing, missing.ReasonCode);

        var ok = await handler.HandleAsync(Context(new SyncEstimateParameters { Path = allowedRoot, Excludes = ["*.log"] }), CancellationToken.None);
        Assert.True(ok.Accepted);
        var data = Assert.IsType<SyncEstimateResult>(ok.Data);
        Assert.Equal(2, data.Files);

        // what goes over the wire is camelCase
        var json = JsonSerializer.Serialize(ok, ProtocolJson.Options);
        Assert.Contains("\"toUploadBytes\":", json, StringComparison.Ordinal);
        Assert.Contains("\"possibleDuplicateFiles\":1", json, StringComparison.Ordinal);

        // the durable inbox keeps only the summary
        Assert.Null(handler.CompactForInbox(ok).Data);
        SqliteConnection.ClearAllPools();
        foreach (var d in new[] { dir, allowedRoot })
        {
            try
            {
                Directory.Delete(d, true);
            }
            catch (IOException)
            {
            }
        }
    }

    internal static TypedCommandContext Context<T>(T parameters) =>
        new("cmd_1", null, "sync.x", "1.0", "test",
            JsonSerializer.Serialize(new { parametersJson = JsonSerializer.Serialize(parameters, ProtocolJson.Options) }));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>AikyDoc Phase 1: per-file status (SA-02) and retry of failed files only (ST-10).</summary>
public sealed class SyncProblemStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cloudorc-problems-" + Guid.NewGuid().ToString("N"));
    private readonly SyncDatabase _db;
    private readonly SyncStore _store;
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    public SyncProblemStoreTests()
    {
        _db = new SyncDatabase(Path.Combine(_dir, "sync.db"), NullLogger<SyncDatabase>.Instance);
        _store = new SyncStore(_db);
        _store.UpsertPolicy(new SyncPolicyDocument { ConnectionId = "syc_1", EffectiveHash = "h", Roots = [new() { RootId = "syr_1", Path = @"D:\Bills" }] }, T0);
        _store.CompleteScan("syr_1", 1, T0);
        _store.SetRootState("syr_1", SyncStates.FileLocked, SyncReasonCodes.Locked, T0.AddMinutes(5));
    }

    private static HashSet<string> Keys(params string[] paths) => paths.Select(SyncStore.KeyOf).ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void ScanProblems_FollowTheLatestScan_AndAttemptsCount()
    {
        _store.ReconcileScanProblems("syr_1", [new("Tally/Data.900", SyncProblemReasons.Locked, "in use", 10), new("Old/x.pdf", SyncProblemReasons.Unreadable)], Keys("a.pdf"), T0);
        Assert.Equal(2, _store.Problems("syr_1", 100).Total);

        // next scan: Data.900 still locked, x.pdf readable again
        _store.ReconcileScanProblems("syr_1", [new("Tally/Data.900", SyncProblemReasons.Locked, "in use", 10)], Keys("a.pdf", "Old/x.pdf"), T0.AddMinutes(5));
        var (total, items) = _store.Problems("syr_1", 100);
        Assert.Equal(1, total);
        var p = Assert.Single(items);
        Assert.Equal("Tally/Data.900", p.Path);
        Assert.Equal(SyncProblemReasons.Locked, p.Reason);
        Assert.Equal(2, p.Attempts);
        Assert.Equal(T0, p.FirstSeenAt);
        Assert.Equal(T0.AddMinutes(5), p.LastSeenAt);
    }

    [Fact]
    public void UploadProblems_StayWhileTheFileExists_AndClearOnSuccessOrDeletion()
    {
        _store.RecordProblem("syr_1", "Scans/big.tif", SyncProblemReasons.TooLarge, "413 AKYS_TOO_LARGE", 9_000_000_000, T0);
        _store.RecordProblem("syr_1", "Scans/gone.pdf", SyncProblemReasons.Rejected, null, 5, T0);

        // a scan does not drop upload problems of files that are still there
        _store.ReconcileScanProblems("syr_1", [], Keys("Scans/big.tif"), T0.AddMinutes(1));
        var (total, items) = _store.Problems("syr_1", 100);
        Assert.Equal(1, total); // gone.pdf no longer exists → forgotten
        Assert.Equal(SyncProblemReasons.TooLarge, Assert.Single(items).Reason);

        _store.ClearProblem("syr_1", "scans/BIG.tif"); // keys are case-insensitive
        Assert.Equal(0, _store.Problems("syr_1", 100).Total);
    }

    [Fact]
    public void UploadProblem_IsResolved_WhenTheCloudNoLongerAsksForTheFile()
    {
        _store.RecordProblem("syr_1", "a.pdf", SyncProblemReasons.Rejected, null, 5, T0);
        _store.RecordProblem("syr_1", "b.pdf", SyncProblemReasons.Rejected, null, 5, T0);
        _store.ReconcileScanProblems("syr_1", [new("c.pdf", SyncProblemReasons.Locked)], Keys("a.pdf", "b.pdf"), T0);
        _store.ClearUploadProblemsExcept("syr_1", Keys("b.pdf"));
        var paths = _store.Problems("syr_1", 100).Items.Select(p => p.Path).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Assert.Equal(["b.pdf", "c.pdf"], paths); // scan-type c.pdf untouched
    }

    [Fact]
    public void RetrySelected_FlagsOnlyThoseFiles_ForcesReRead_AndRunsTheRootNow()
    {
        _store.UpsertFile("syr_1", "Tally/Data.900", 10, 777, new string('a', 64), SyncFileStates.Pending);
        _store.UpsertFile("syr_1", "ok.pdf", 3, 888, new string('b', 64), SyncFileStates.Synced);
        _store.ReconcileScanProblems("syr_1", [new("Tally/Data.900", SyncProblemReasons.Locked), new("other.pdf", SyncProblemReasons.Locked)], Keys("ok.pdf"), T0);

        Assert.Equal(0, _store.RequestRetry("syr_1", ["not-a-problem.pdf"]));
        Assert.True(_store.Roots().Single().NextAttemptAt is not null); // nothing matched → root left alone

        Assert.Equal(1, _store.RequestRetry("syr_1", ["tally/data.900"]));
        var items = _store.Problems("syr_1", 100).Items;
        Assert.True(items.Single(p => p.Path == "Tally/Data.900").RetryRequested);
        Assert.False(items.Single(p => p.Path == "other.pdf").RetryRequested);

        var files = _store.Files("syr_1");
        Assert.Equal(-1, files[SyncStore.KeyOf("Tally/Data.900")].MtimeTicks); // fingerprint invalidated → re-hashed
        Assert.Equal(888, files[SyncStore.KeyOf("ok.pdf")].MtimeTicks);          // synced file untouched

        var root = _store.Roots().Single();
        Assert.True(root.RescanRequested);
        Assert.Null(root.NextAttemptAt); // backoff skipped
    }

    [Fact]
    public void RetryAll_FlagsEveryProblemOfTheRoot_AndTheNextScanClearsTheFlag()
    {
        _store.ReconcileScanProblems("syr_1", [new("a.pdf", SyncProblemReasons.Locked), new("b.pdf", SyncProblemReasons.ChangedDuringRead)], Keys(), T0);
        Assert.Equal(2, _store.RequestRetry("syr_1", null));
        Assert.All(_store.Problems("syr_1", 100).Items, p => Assert.True(p.RetryRequested));

        _store.ReconcileScanProblems("syr_1", [new("a.pdf", SyncProblemReasons.Locked)], Keys("b.pdf"), T0.AddMinutes(1));
        var still = Assert.Single(_store.Problems("syr_1", 100).Items);
        Assert.False(still.RetryRequested); // it was tried again and is still locked
    }

    [Fact]
    public void ProblemsAndTotals_AreLimited_AndRemovedWithTheRoot()
    {
        var many = Enumerable.Range(0, 30).Select(i => new ScanProblem($"f{i}.pdf", SyncProblemReasons.Locked)).ToList();
        _store.ReconcileScanProblems("syr_1", many, Keys(), T0);
        _store.UpsertFile("syr_1", "ok.pdf", 3, 1, new string('b', 64), SyncFileStates.Synced);
        _store.UpsertFile("syr_1", "ok2.pdf", 4, 1, new string('b', 64), SyncFileStates.Synced);
        var (total, items) = _store.Problems("syr_1", 10);
        Assert.Equal(30, total);
        Assert.Equal(10, items.Count);
        Assert.Equal((2, 7L), _store.SyncedTotals("syr_1"));

        Assert.True(_store.RemoveConnection("syc_1"));
        Assert.Equal(0, _store.Problems("syr_1", 10).Total);
    }

    [Fact]
    public void ProblemTable_DoesNotBumpTheSchemaVersion_SoAnOlderAgentKeepsItsPolicy()
    {
        var version = _db.Run(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        });
        Assert.Equal(1, version);
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }
}

public sealed class SyncScannerProblemTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cloudorc-scanp-" + Guid.NewGuid().ToString("N"));

    public SyncScannerProblemTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Tally"));
        File.WriteAllText(Path.Combine(_root, "Tally", "Data.900"), "tally data");
        File.WriteAllText(Path.Combine(_root, "ok.pdf"), "pdf");
    }

    [Fact]
    public async Task LockedFile_IsListedWithItsReason()
    {
        await using var exclusive = new FileStream(Path.Combine(_root, "Tally", "Data.900"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var scan = await SyncScanner.ScanAsync(_root, new SyncGlob([]), new Dictionary<string, SyncFileRecord>(), new ByteRateLimiter(() => 0), CancellationToken.None);
        var p = Assert.Single(scan.Problems);
        Assert.Equal("Tally/Data.900", p.RelPath);
        Assert.Equal(SyncProblemReasons.Locked, p.Reason);
        Assert.Equal(10, p.Size);
        Assert.Single(scan.Files); // ok.pdf still synced
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }
}

public class SyncRetryValidationTests
{
    [Theory]
    [InlineData("Tally/Data.900", true)]
    [InlineData("a b/c.pdf", true)]
    [InlineData("../etc/passwd", false)]
    [InlineData("a/../../b", false)]
    [InlineData(@"C:\Windows\x", false)]
    [InlineData("C:x", false)]
    [InlineData("/abs/path", false)]
    [InlineData(@"a\b.pdf", false)]
    [InlineData("", false)]
    [InlineData("a\u0000b", false)]
    public void RelativePaths_AreChecked(string path, bool ok) =>
        Assert.Equal(ok, SyncRetryFilesHandler.IsSafeRelPath(path));

    [Fact]
    public void NewCommands_AreAllowListed()
    {
        Assert.True(SyncCommandTypes.IsSync("sync.estimate"));
        Assert.True(SyncCommandTypes.IsSync("sync.status"));
        Assert.True(SyncCommandTypes.IsSync("sync.retry_files"));
    }

    [Theory]
    [InlineData("413 AKYS_TOO_LARGE file exceeds limit", SyncProblemReasons.TooLarge)]
    [InlineData("422 AKYS_CHECKSUM_MISMATCH", SyncProblemReasons.Rejected)]
    [InlineData(null, SyncProblemReasons.Rejected)]
    public void UploadRejection_IsClassified(string? detail, string expected) =>
        Assert.Equal(expected, SyncCoordinator.RejectReason(detail));
}
