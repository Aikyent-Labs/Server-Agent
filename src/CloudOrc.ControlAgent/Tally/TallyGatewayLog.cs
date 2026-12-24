using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>One line of the tally-gateway log: never a body, never a secret, token or signature.</summary>
public sealed class TallyGatewayLogEntry
{
    [JsonPropertyName("ts")] public DateTimeOffset Timestamp { get; init; }

    /// <summary>"command" (one tally.http.post), "refused" (validation), "stuck" (watchdog), "allowlist", "inventory".</summary>
    [JsonPropertyName("event")] public string Event { get; init; } = "command";

    [JsonPropertyName("commandId")] public string? CommandId { get; init; }

    [JsonPropertyName("commandType")] public string? CommandType { get; init; }

    [JsonPropertyName("port")] public int? Port { get; init; }

    [JsonPropertyName("bodyBytes")] public int? BodyBytes { get; init; }

    /// <summary>SHA-256 of the request body (lower hex) - identifies the request without logging it.</summary>
    [JsonPropertyName("bodySha256")] public string? BodySha256 { get; init; }

    [JsonPropertyName("contentType")] public string? ContentType { get; init; }

    [JsonPropertyName("company")] public string? Company { get; init; }

    [JsonPropertyName("timeoutSec")] public int? TimeoutSec { get; init; }

    [JsonPropertyName("queueWaitMs")] public long? QueueWaitMs { get; init; }

    [JsonPropertyName("pingMs")] public long? PingMs { get; init; }

    [JsonPropertyName("connectMs")] public long? ConnectMs { get; init; }

    [JsonPropertyName("sendMs")] public long? SendMs { get; init; }

    [JsonPropertyName("firstByteMs")] public long? FirstByteMs { get; init; }

    [JsonPropertyName("readMs")] public long? ReadMs { get; init; }

    [JsonPropertyName("httpStatus")] public int? HttpStatus { get; init; }

    [JsonPropertyName("bytesSent")] public long? BytesSent { get; init; }

    [JsonPropertyName("bytesReceived")] public long? BytesReceived { get; init; }

    [JsonPropertyName("responseBytes")] public int? ResponseBytes { get; init; }

    [JsonPropertyName("truncated")] public bool? Truncated { get; init; }

    /// <summary>"OK" or the error code.</summary>
    [JsonPropertyName("result")] public string? Result { get; init; }

    [JsonPropertyName("phase")] public string? Phase { get; init; }

    [JsonPropertyName("detail")] public string? Detail { get; init; }

    [JsonPropertyName("inFlight")] public int? InFlight { get; init; }

    [JsonPropertyName("latencyMs")] public long? LatencyMs { get; init; }

    [JsonPropertyName("message")] public string? Message { get; init; }

    [JsonPropertyName("agentVersion")] public string? AgentVersion { get; init; }
}

/// <summary>
/// %ProgramData%\CloudOrc\ControlAgent\logs\tally-gateway-YYYYMMDD.log: one JSON line per Tally command (and per
/// refused command / stuck-call abort / allowlist change). Daily files, kept <c>GatewayLogRetainDays</c> days, at most
/// <c>GatewayLogMaxFileMb</c> per file (then -1, -2 ...). When <c>LogsReadableByUsers</c> is on, each file gets a
/// read-only ACE for the local Users group and the logs folder a list-only ACE, so a non-admin can open and share
/// this log - the Control Agent's own controlagent-*.log files keep their SYSTEM/Administrators-only ACL.
/// Writing never throws: a full disk or a locked file costs a log line, never a Tally command.
/// </summary>
public sealed class TallyGatewayLog
{
    public const string FilePrefix = "tally-gateway-";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _directory;
    private readonly bool _readableByUsers;
    private readonly int _retainDays;
    private readonly long _maxFileBytes;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private string? _currentDay;
    private bool _folderAclDone;
    private readonly HashSet<string> _aclDone = new(StringComparer.OrdinalIgnoreCase);

    public TallyGatewayLog(string directory, TallyGatewayOptions options, TimeProvider time, ILogger logger)
    {
        _directory = directory;
        _readableByUsers = options.LogsReadableByUsers;
        _retainDays = Math.Clamp(options.GatewayLogRetainDays, 1, 365);
        _maxFileBytes = Math.Clamp(options.GatewayLogMaxFileMb, 1, 1024) * 1024L * 1024L;
        _time = time;
        _logger = logger;
    }

    public string Directory => _directory;

    public void Write(TallyGatewayLogEntry entry)
    {
        try
        {
            var line = JsonSerializer.Serialize(entry, Json);
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                var day = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                System.IO.Directory.CreateDirectory(_directory);
                if (!string.Equals(day, _currentDay, StringComparison.Ordinal))
                {
                    _currentDay = day;
                    Prune(now);
                }

                var path = CurrentFile(day);
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
                EnsureReadable(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not write the tally-gateway log.");
        }
    }

    /// <summary>Last <paramref name="count"/> lines (oldest first) across the newest files, plus the file names read.</summary>
    public (IReadOnlyList<string> Lines, IReadOnlyList<string> Files) Tail(int count)
    {
        count = Math.Clamp(count, 1, 200);
        lock (_gate)
        {
            if (!System.IO.Directory.Exists(_directory))
            {
                return ([], []);
            }

            var files = System.IO.Directory.GetFiles(_directory, FilePrefix + "*.log")
                .OrderByDescending(f => SortKey(Path.GetFileName(f)), StringComparer.Ordinal)
                .ToList();
            var lines = new List<string>();
            var used = new List<string>();
            foreach (var file in files)
            {
                var fileLines = ReadLinesShared(file);
                used.Add(Path.GetFileName(file));
                lines.InsertRange(0, fileLines.Skip(Math.Max(0, fileLines.Count - (count - lines.Count))));
                if (lines.Count >= count)
                {
                    break;
                }
            }

            used.Reverse();
            return (lines, used);
        }
    }

    private static List<string> ReadLinesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // Only the tail matters: skip to the last 1 MB of a large file.
        if (stream.Length > 1024 * 1024)
        {
            stream.Seek(-1024 * 1024, SeekOrigin.End);
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var lines = new List<string>();
        string? line;
        var first = stream.Position != 0;
        while ((line = reader.ReadLine()) is not null)
        {
            if (first)
            {
                first = false; // probably a partial line after the seek
                continue;
            }

            if (line.Length > 0)
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    /// <summary>tally-gateway-20261221.log &lt; tally-gateway-20261221-1.log &lt; tally-gateway-20261221-2.log.</summary>
    private static string SortKey(string name)
    {
        var stem = name[FilePrefix.Length..^4];
        var dash = stem.IndexOf('-');
        var day = dash < 0 ? stem : stem[..dash];
        var n = dash < 0 ? 0 : int.TryParse(stem[(dash + 1)..], out var i) ? i : 0;
        return day + n.ToString("D4", CultureInfo.InvariantCulture);
    }

    private string CurrentFile(string day)
    {
        var path = Path.Combine(_directory, $"{FilePrefix}{day}.log");
        var n = 0;
        while (File.Exists(path) && new FileInfo(path).Length >= _maxFileBytes && n < 999)
        {
            n++;
            path = Path.Combine(_directory, $"{FilePrefix}{day}-{n}.log");
        }

        return path;
    }

    private void Prune(DateTimeOffset now)
    {
        var oldest = now.UtcDateTime.Date.AddDays(-(_retainDays - 1)).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        foreach (var file in System.IO.Directory.GetFiles(_directory, FilePrefix + "*.log"))
        {
            var name = Path.GetFileName(file);
            if (name.Length < FilePrefix.Length + 8)
            {
                continue;
            }

            var day = name.Substring(FilePrefix.Length, 8);
            if (string.CompareOrdinal(day, oldest) < 0)
            {
                try
                {
                    File.Delete(file);
                    _aclDone.Remove(file);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not delete old tally-gateway log {File}.", name);
                }
            }
        }
    }

    private void EnsureReadable(string path)
    {
        if (!_readableByUsers || !OperatingSystem.IsWindows() || _aclDone.Contains(path))
        {
            return;
        }

        try
        {
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            if (!_folderAclDone)
            {
                // List the folder (names only) - this folder only, nothing inherited by the other logs.
                var dir = new DirectoryInfo(_directory);
                var dirAcl = dir.GetAccessControl();
                dirAcl.AddAccessRule(new FileSystemAccessRule(users,
                    FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes | FileSystemRights.Synchronize,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                dir.SetAccessControl(dirAcl);
                _folderAclDone = true;
            }

            var file = new FileInfo(path);
            var acl = file.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Read | FileSystemRights.Synchronize, AccessControlType.Allow));
            file.SetAccessControl(acl);
            _aclDone.Add(path);
        }
        catch (Exception ex)
        {
            _aclDone.Add(path); // do not retry on every line
            _logger.LogDebug(ex, "Could not make {File} readable by Users.", Path.GetFileName(path));
        }
    }
}
