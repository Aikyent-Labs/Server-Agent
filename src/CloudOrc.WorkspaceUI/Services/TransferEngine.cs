using System.Diagnostics;
using System.IO;

namespace CloudOrc.WorkspaceUI.Services;

public enum ScanResult
{
    Clean,
    Threat,
    Unavailable
}

/// <summary>
/// Moves one file between the user's PC (the session's redirected drives, \\tsclient\X) and their workspace,
/// in chunks with progress and cancel. A copy goes to "&lt;target&gt;.cloudorc-part" first: cancel / failure
/// keeps the part, and Retry continues from where it stopped (resume) instead of starting over. Only a
/// complete copy is renamed to the real name. Uploads are scanned with Microsoft Defender where available.
/// </summary>
public static class TransferEngine
{
    public const int ChunkBytes = 1024 * 1024;
    public const string PartSuffix = ".cloudorc-part";
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(3);

    public static string PartPath(string target) => target + PartSuffix;

    /// <summary>Bytes already copied by an earlier, interrupted attempt (0 when none).</summary>
    public static long ResumeOffset(string target)
    {
        var part = PartPath(target);
        return File.Exists(part) ? new FileInfo(part).Length : 0;
    }

    /// <summary>Copies <paramref name="source"/> to <paramref name="target"/>, resuming a part left by an earlier attempt.</summary>
    public static async Task CopyAsync(string source, string target, IProgress<long>? progress, CancellationToken ct, int chunkBytes = ChunkBytes)
    {
        var part = PartPath(target);
        var total = new FileInfo(source).Length;
        var done = ResumeOffset(target);
        if (done > total)
        {
            File.Delete(part); // the source changed since: start over
            done = 0;
        }

        await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, chunkBytes, useAsync: true))
        await using (var output = new FileStream(part, done > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, chunkBytes, useAsync: true))
        {
            input.Seek(done, SeekOrigin.Begin);
            var buffer = new byte[chunkBytes];
            progress?.Report(done);
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, chunkBytes), ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                progress?.Report(done);
            }

            await output.FlushAsync(ct).ConfigureAwait(false);
        }

        if (new FileInfo(part).Length != total) throw new IOException("The copy is incomplete.");
        File.Move(part, target, overwrite: false);
    }

    /// <summary>"Report.pdf" in a folder that already has it -> "Report (2).pdf" (never overwrites a file).</summary>
    public static string UniqueTarget(string folder, string fileName)
    {
        var target = Path.Combine(folder, fileName);
        if (!File.Exists(target)) return target;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }

        return Path.Combine(folder, $"{stem} ({Guid.NewGuid():N}){ext}");
    }

    /// <summary>True for a path on the user's own PC as seen from the session (\\tsclient\C\...).</summary>
    public static bool IsPcPath(string? path) =>
        path is not null && path.StartsWith(@"\\tsclient\", StringComparison.OrdinalIgnoreCase) && path.Length > 12;

    /// <summary>
    /// TSPlus HTML5 (browser) session: the browser's transfer folder, \\tsclient\WebFile. A file copied into it
    /// is offered by the TSPlus web client as a download in the user's browser; files the user uploads with
    /// the browser's upload button land there. Null in any other session.
    /// </summary>
    public static string? BrowserFolder()
    {
        const string web = @"\\tsclient\WebFile";
        try { return Directory.Exists(web) ? web : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The PC drives shared into this session (Remote Desktop "Drives" redirection), e.g. \\tsclient\C.</summary>
    public static IReadOnlyList<string> PcDrives()
    {
        var found = new List<string>();
        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            var root = $@"\\tsclient\{letter}";
            try
            {
                if (Directory.Exists(root)) found.Add(root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // not shared
            }
        }

        return found;
    }

    /// <summary>Scans one file with Microsoft Defender (MpCmdRun). No Defender / scan error = Unavailable.</summary>
    public static async Task<ScanResult> ScanAsync(string file, CancellationToken ct, string? scannerPath = null)
    {
        var exe = scannerPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        if (!File.Exists(exe)) return ScanResult.Unavailable;
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in new[] { "-Scan", "-ScanType", "3", "-File", file, "-DisableRemediation" }) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return ScanResult.Unavailable;
            _ = p.StandardOutput.ReadToEndAsync(ct);
            _ = p.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ScanTimeout);
            try
            {
                await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already gone */ }
                if (ct.IsCancellationRequested) throw;
                return ScanResult.Unavailable;
            }

            // MpCmdRun: 0 = no threat, 2 = threat found; anything else = the scan did not run.
            return p.ExitCode switch
            {
                0 => ScanResult.Clean,
                2 => ScanResult.Threat,
                _ => ScanResult.Unavailable
            };
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write($"scan {Path.GetFileName(file)}: {ex.Message}");
            return ScanResult.Unavailable;
        }
    }
}
