using System.IO;
using CloudOrc.WorkspaceUI.Services;
using CloudOrc.WorkspaceUI.Ui;
using Xunit;

namespace CloudOrc.WorkspaceUI.Tests;

public sealed class TransferEngineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cloudorc-transfer-" + Guid.NewGuid().ToString("N"));

    public TransferEngineTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string MakeFile(string name, int bytes)
    {
        var path = Path.Combine(_dir, name);
        var data = new byte[bytes];
        new Random(42).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    [Fact]
    public async Task Copies_in_chunks_with_progress_and_no_part_left()
    {
        var src = MakeFile("a.bin", 10_000);
        var dst = Path.Combine(_dir, "out", "a.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        var reports = new List<long>();
        await TransferEngine.CopyAsync(src, dst, new SyncProgress(reports.Add), CancellationToken.None, chunkBytes: 1024);
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(dst));
        Assert.False(File.Exists(TransferEngine.PartPath(dst)));
        Assert.Equal(10_000, reports[^1]);
        Assert.True(reports.Count >= 10); // one report per chunk
    }

    [Fact]
    public async Task Cancel_keeps_the_part_and_retry_resumes_from_there()
    {
        var src = MakeFile("big.bin", 20_000);
        var dst = Path.Combine(_dir, "big-copy.bin");
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(done => { if (done >= 8_000) cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TransferEngine.CopyAsync(src, dst, progress, cts.Token, chunkBytes: 1024));

        Assert.False(File.Exists(dst));
        var resumedAt = TransferEngine.ResumeOffset(dst);
        Assert.InRange(resumedAt, 8_000, 19_999);

        long firstReport = -1;
        await TransferEngine.CopyAsync(src, dst, new SyncProgress(d => { if (firstReport < 0) firstReport = d; }), CancellationToken.None, chunkBytes: 1024);
        Assert.Equal(resumedAt, firstReport); // continued, did not start over
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(dst));
        Assert.Equal(0, TransferEngine.ResumeOffset(dst));
    }

    [Fact]
    public async Task A_part_larger_than_the_source_starts_over()
    {
        var src = MakeFile("s.bin", 3_000);
        var dst = Path.Combine(_dir, "s-copy.bin");
        File.WriteAllBytes(TransferEngine.PartPath(dst), new byte[5_000]);
        await TransferEngine.CopyAsync(src, dst, null, CancellationToken.None, chunkBytes: 1024);
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(dst));
    }

    [Fact]
    public void Never_overwrites_an_existing_file()
    {
        File.WriteAllText(Path.Combine(_dir, "Report.pdf"), "x");
        File.WriteAllText(Path.Combine(_dir, "Report (2).pdf"), "x");
        Assert.Equal(Path.Combine(_dir, "Report (3).pdf"), TransferEngine.UniqueTarget(_dir, "Report.pdf"));
        Assert.Equal(Path.Combine(_dir, "New.pdf"), TransferEngine.UniqueTarget(_dir, "New.pdf"));
    }

    [Theory]
    [InlineData(@"\\tsclient\C\Users\me\a.pdf", true)]
    [InlineData(@"\\TSCLIENT\D\a.pdf", true)]
    [InlineData(@"\\tsclient\", false)]
    [InlineData(@"C:\Users\me\a.pdf", false)]
    [InlineData(@"\\server\share\a.pdf", false)]
    [InlineData(null, false)]
    public void Pc_paths_are_the_session_shared_drives(string? path, bool pc)
    {
        Assert.Equal(pc, TransferEngine.IsPcPath(path));
    }

    [Fact]
    public async Task No_scanner_means_unavailable_not_clean()
    {
        var f = MakeFile("x.txt", 10);
        Assert.Equal(ScanResult.Unavailable, await TransferEngine.ScanAsync(f, CancellationToken.None, Path.Combine(_dir, "missing.exe")));
    }

    [Fact]
    public void Transfer_line_texts()
    {
        var vm = new TransferVm { Upload = true, FileName = "a.pdf", SizeBytes = 2 * 1024 * 1024 };
        vm.ShowProgress(1024 * 1024);
        Assert.Equal(50, vm.Percent);
        Assert.True(vm.Running);
        Assert.True(vm.CanCancel);
        Assert.StartsWith("Uploading 50%", vm.StatusText);

        var done = TransferVm.FromHistory(new TransferDto { Direction = "UPLOAD", FileName = "a.pdf", SizeBytes = 5, Status = "COMPLETED", ScanState = "CLEAN" });
        Assert.Equal("Done · scanned, no threats", done.StatusText);
        Assert.Equal("ok", done.Tone);
        var blocked = TransferVm.FromHistory(new TransferDto { Direction = "DOWNLOAD", FileName = "t.exe", Status = "BLOCKED", Message = "This file type is not allowed by your administrator." });
        Assert.Equal("bad", blocked.Tone);
        Assert.Contains("not allowed", blocked.StatusText);
    }
}
