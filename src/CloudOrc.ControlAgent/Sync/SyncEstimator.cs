using System.Diagnostics;
using CloudOrc.Agent.Contracts.Sync;

namespace CloudOrc.ControlAgent.Sync;

/// <summary>
/// sync.estimate (AikyDoc guide §04A Bulk UX, SV-10 "Bulk import review"): before a folder is synced,
/// tell the user how many files and bytes it holds, what is already in the cloud, what is too large and
/// which files look like copies of each other - so quota and time can be judged before anything starts.
///
/// Cheap by design: only directory metadata is read (name, size, mtime), never file contents, so it is
/// safe to run on a busy Tally server. It follows exactly the scanner's rules (excludes, built-in skips,
/// no junctions/symlinks, no system/temporary files), so the numbers match what a sync would send.
/// A time budget bounds it; the result says when the walk was cut short.
///
/// "Possible duplicates" = same file name and same size in different folders. Exact duplicates (same
/// SHA-256) are only known after hashing; the cloud de-duplicates those itself at upload time.
/// </summary>
public static class SyncEstimator
{
    public const int DefaultSeconds = 20;
    public const int MaxSeconds = 60;
    public const int MaxFiles = SyncScanner.MaxFilesPerRoot;
    private const int TopLargest = 10;
    private const int TopExtensions = 10;
    private const int DuplicateExamples = 10;
    private const int PathsPerDuplicateGroup = 5;

    public static SyncEstimateResult Estimate(
        string root,
        SyncGlob excludes,
        IReadOnlyDictionary<string, SyncFileRecord>? syncedCache,
        long? maxFileBytes,
        TimeSpan budget,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var builtIn = new SyncGlob(SyncGlob.BuiltIn);
        int files = 0, folders = 0, skipped = 0, unreadable = 0, syncedFiles = 0, tooLargeFiles = 0;
        long bytes = 0, syncedBytes = 0, tooLargeBytes = 0;
        var truncated = false;
        var largest = new PriorityQueue<SyncEstimateFile, long>(); // min-heap of the current top N
        var extensions = new Dictionary<string, (int Files, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        var byNameAndSize = new Dictionary<(string Name, long Size), List<string>>();

        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(root));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (sw.Elapsed > budget || files >= MaxFiles)
            {
                truncated = true;
                break;
            }

            var dir = stack.Pop();
            List<FileSystemInfo> children;
            try
            {
                children = dir.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = false, RecurseSubdirectories = false, AttributesToSkip = 0 }).ToList();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                unreadable++;
                continue;
            }

            foreach (var child in children)
            {
                var rel = Path.GetRelativePath(root, child.FullName).Replace('\\', '/');
                if (excludes.IsMatch(rel) || builtIn.IsMatch(rel) || child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    skipped++;
                    continue;
                }

                if (child is DirectoryInfo d)
                {
                    folders++;
                    stack.Push(d);
                    continue;
                }

                if (child is not FileInfo f || f.Attributes.HasFlag(FileAttributes.System) || f.Attributes.HasFlag(FileAttributes.Temporary))
                {
                    skipped++;
                    continue;
                }

                long size;
                long mtimeTicks;
                try
                {
                    size = f.Length;
                    mtimeTicks = f.LastWriteTimeUtc.Ticks;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped++;
                    continue;
                }

                files++;
                bytes += size;

                if (syncedCache is not null && syncedCache.TryGetValue(SyncStore.KeyOf(rel), out var known)
                    && known.State == SyncFileStates.Synced && known.Size == size && known.MtimeTicks == mtimeTicks)
                {
                    syncedFiles++;
                    syncedBytes += size;
                }
                else if (maxFileBytes is > 0 && size > maxFileBytes)
                {
                    tooLargeFiles++;
                    tooLargeBytes += size;
                }

                largest.Enqueue(new SyncEstimateFile(rel, size), size);
                if (largest.Count > TopLargest)
                {
                    largest.Dequeue();
                }

                var ext = Path.GetExtension(f.Name) is { Length: > 0 } e ? e.ToLowerInvariant() : "(none)";
                extensions[ext] = extensions.TryGetValue(ext, out var agg) ? (agg.Files + 1, agg.Bytes + size) : (1, size);

                if (size > 0)
                {
                    var key = (f.Name.ToLowerInvariant(), size);
                    if (!byNameAndSize.TryGetValue(key, out var paths))
                    {
                        byNameAndSize[key] = paths = [];
                    }

                    paths.Add(rel);
                }
            }
        }

        var dupGroups = byNameAndSize.Where(kv => kv.Value.Count > 1).ToList();
        var dupFiles = dupGroups.Sum(g => g.Value.Count - 1); // the extra copies
        var dupBytes = dupGroups.Sum(g => (g.Value.Count - 1) * g.Key.Size);
        var examples = dupGroups
            .OrderByDescending(g => (g.Value.Count - 1) * g.Key.Size)
            .Take(DuplicateExamples)
            .Select(g => new SyncEstimateDuplicateGroup(g.Key.Name, g.Key.Size, g.Value.Count, g.Value.OrderBy(p => p, StringComparer.Ordinal).Take(PathsPerDuplicateGroup).ToList()))
            .ToList();

        var top = new List<SyncEstimateFile>();
        while (largest.Count > 0)
        {
            top.Add(largest.Dequeue());
        }

        top.Reverse(); // biggest first

        var toUploadFiles = files - syncedFiles - tooLargeFiles;
        var toUploadBytes = bytes - syncedBytes - tooLargeBytes;
        return new SyncEstimateResult(
            root,
            files,
            folders,
            bytes,
            skipped,
            unreadable,
            syncedFiles,
            syncedBytes,
            Math.Max(0, toUploadFiles),
            Math.Max(0, toUploadBytes),
            tooLargeFiles,
            tooLargeBytes,
            dupFiles,
            dupBytes,
            examples,
            top,
            extensions.OrderByDescending(kv => kv.Value.Bytes).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(TopExtensions)
                .Select(kv => new SyncEstimateExtension(kv.Key, kv.Value.Files, kv.Value.Bytes)).ToList(),
            truncated,
            sw.ElapsedMilliseconds);
    }
}
