using System.Diagnostics;
using System.Text.Json;
using CloudOrc.Agent.Contracts.FileTransfer;
using CloudOrc.ControlAgent.Commands;
using CloudOrc.ControlAgent.Configuration;
using CloudOrc.ControlAgent.FileTransfer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace CloudOrc.ControlAgent.Tests.FileTransfer;

/// <summary>
/// Real-network speed check against the backend staging route behind a per-connection throttle
/// (scratch bench-server.mjs). Runs only when FILEFETCH_BENCH points at its bench.json; otherwise it returns at once.
/// </summary>
public sealed class FileFetchBenchmarkTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ParallelRanges_AreSeveralTimesFaster_ThanOneConnection()
    {
        var benchFile = Environment.GetEnvironmentVariable("FILEFETCH_BENCH");
        if (string.IsNullOrWhiteSpace(benchFile) || !File.Exists(benchFile)) return;

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(benchFile));
        var url = doc.RootElement.GetProperty("url").GetString()!;
        var sha = doc.RootElement.GetProperty("sha").GetString()!;
        var size = doc.RootElement.GetProperty("size").GetInt64();
        var dir = Path.Combine(Path.GetTempPath(), "cevbench-" + Guid.NewGuid().ToString("N"));

        using var handler = new FileFetchHandler(
            Options.Create(new FileFetchOptions { AllowLoopbackHttp = true }),
            Options.Create(new BackendConnectionOptions { Url = "wss://api.cloudorc.example/agent" }),
            NullLogger<FileFetchHandler>.Instance);

        async Task<double> Run(int parallel)
        {
            var p = new FileFetchParameters
            {
                TransferId = "bench-" + parallel, Url = url, DestinationPath = Path.Combine(dir, $"p{parallel}.bin"),
                SizeBytes = size, Sha256 = sha, Parallel = parallel, ChunkBytes = 2L * 1024 * 1024
            };
            var raw = JsonSerializer.Serialize(new { commandId = "c", commandType = FileTransferCommandTypes.Fetch, parametersJson = JsonSerializer.Serialize(p) });
            var clock = Stopwatch.StartNew();
            var result = await handler.HandleAsync(new TypedCommandContext("c", null, FileTransferCommandTypes.Fetch, "1.0", "bench", raw), CancellationToken.None);
            clock.Stop();
            Assert.True(result.Accepted, result.Message);
            var mbps = size / 1048576d / clock.Elapsed.TotalSeconds;
            output.WriteLine($"parallel={parallel}: {clock.Elapsed.TotalSeconds:F1} s, {mbps:F2} MB/s");
            return clock.Elapsed.TotalSeconds;
        }

        try
        {
            var one = await Run(1);
            var six = await Run(6);
            output.WriteLine($"speed-up: {one / six:F1}x");
            Assert.True(one / six >= 3.5, $"expected >= 3.5x, got {one / six:F1}x");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
