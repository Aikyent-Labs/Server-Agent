using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using CloudOrc.Agent.Contracts.Backup;
using CloudOrc.WatchdogAgent.Provisioning;

namespace CloudOrc.WatchdogAgent.JobsFeed.Diagnostics;

// Every check here only READS. None of them can create, change or delete anything on the server.

/// <summary>service {name} → installed? running? start type.</summary>
public sealed class ServiceCheck : IDiagnoseCheck
{
    public string Kind => "service";

    public Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var name = DiagnoseJson.GetString(parameters, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return Task.FromResult(DiagnoseCheckResult.Failed(Kind, "params.name is required"));
        }

        try
        {
            using var sc = new ServiceController(name);
            var status = sc.Status.ToString();
            var startType = sc.StartType.ToString();
            var running = sc.Status == ServiceControllerStatus.Running;
            return Task.FromResult(new DiagnoseCheckResult
            {
                Kind = Kind,
                Ok = running,
                Detail = $"service '{name}' is {status} (start type {startType})",
                Evidence = new() { ["name"] = name, ["installed"] = true, ["status"] = status, ["startType"] = startType, ["pid"] = ServiceProcessLocator.TryGetProcessId(name) }
            });
        }
        catch (InvalidOperationException)
        {
            return Task.FromResult(new DiagnoseCheckResult
            {
                Kind = Kind,
                Ok = false,
                Detail = $"service '{name}' is not installed",
                Evidence = new() { ["name"] = name, ["installed"] = false }
            });
        }
    }
}

/// <summary>disk → free / total of every fixed drive. Not ok when a drive has less than 1 GB free.</summary>
public sealed class DiskCheck : IDiagnoseCheck
{
    public string Kind => "disk";

    public Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var drives = ServerSnapshotCollector.Drives();
        var low = drives.Where(d => d.FreeMb < 1024).Select(d => d.Letter + ":").ToList();
        return Task.FromResult(new DiagnoseCheckResult
        {
            Kind = Kind,
            Ok = low.Count == 0,
            Detail = low.Count == 0
                ? string.Join(", ", drives.Select(d => $"{d.Letter}: {d.FreeMb / 1024.0:F1} of {d.TotalMb / 1024.0:F1} GB free"))
                : $"low free space on {string.Join(", ", low)}",
            Evidence = new()
            {
                ["disks"] = drives.Select(d => new { drive = d.Letter + ":", freeGb = Math.Round(d.FreeMb / 1024.0, 1), totalGb = Math.Round(d.TotalMb / 1024.0, 1) }).ToList()
            }
        });
    }
}

/// <summary>localUser {username} → exists, enabled, locked out, local groups (NetUserGetInfo; no PowerShell).</summary>
public sealed class LocalUserCheck : IDiagnoseCheck
{
    public string Kind => "localUser";

    public Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var username = NetApi.LocalName(DiagnoseJson.GetString(parameters, "username"));
        if (string.IsNullOrWhiteSpace(username))
        {
            return Task.FromResult(DiagnoseCheckResult.Failed(Kind, "params.username is required"));
        }

        var info = NetApi.GetUser(username);
        if (info is null)
        {
            return Task.FromResult(new DiagnoseCheckResult
            {
                Kind = Kind,
                Ok = false,
                Detail = $"local user '{username}' does not exist",
                Evidence = new() { ["username"] = username, ["exists"] = false }
            });
        }

        var (flags, error) = info.Value;
        if (error != 0)
        {
            return Task.FromResult(DiagnoseCheckResult.Failed(Kind, $"could not read user '{username}' (NetUserGetInfo error {error})"));
        }

        var disabled = (flags & NetApi.UfAccountDisable) != 0;
        var locked = (flags & NetApi.UfLockout) != 0;
        var groups = NetApi.GetUserLocalGroups(username);
        return Task.FromResult(new DiagnoseCheckResult
        {
            Kind = Kind,
            Ok = !disabled && !locked,
            Detail = $"local user '{username}' exists, {(disabled ? "DISABLED" : "enabled")}{(locked ? ", LOCKED OUT" : "")}, groups: {(groups.Count == 0 ? "(none)" : string.Join(", ", groups))}",
            Evidence = new()
            {
                ["username"] = username,
                ["exists"] = true,
                ["enabled"] = !disabled,
                ["lockedOut"] = locked,
                ["passwordNeverExpires"] = (flags & NetApi.UfDontExpirePasswd) != 0,
                ["groups"] = groups
            }
        });
    }
}

/// <summary>localGroup {name | "sid:S-1-5-32-555"} → exists, members.</summary>
public sealed class LocalGroupCheck : IDiagnoseCheck
{
    public string Kind => "localGroup";

    public Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var requested = DiagnoseJson.GetString(parameters, "name");
        var name = NetApi.ResolveGroupName(requested);
        if (string.IsNullOrWhiteSpace(name))
        {
            return Task.FromResult(DiagnoseCheckResult.Failed(Kind, "params.name is required (a group name or sid:S-1-...)"));
        }

        var (exists, members, error) = NetApi.GetGroupMembers(name);
        if (error != 0)
        {
            return Task.FromResult(DiagnoseCheckResult.Failed(Kind, $"could not read group '{name}' (NetLocalGroupGetMembers error {error})"));
        }

        return Task.FromResult(new DiagnoseCheckResult
        {
            Kind = Kind,
            Ok = exists,
            Detail = exists
                ? $"local group '{name}' has {members.Count} member(s){(members.Count > 0 ? ": " + string.Join(", ", members.Take(50)) : "")}"
                : $"local group '{name}' does not exist",
            Evidence = new() { ["name"] = name, ["requested"] = requested, ["exists"] = exists, ["members"] = members }
        });
    }
}

/// <summary>
/// pathAccess {path, principals[]} → does the path exist; for every principal an ALLOW rule with at least
/// Read &amp; Execute (RX / Modify / Full)? DENY entries are reported too. Uses icacls (read-only listing).
/// </summary>
public sealed class PathAccessCheck(Func<string, CancellationToken, Task<(int ExitCode, string Output)>>? runIcacls = null) : IDiagnoseCheck
{
    public string Kind => "pathAccess";

    public async Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var path = DiagnoseJson.GetString(parameters, "path");
        var principals = DiagnoseJson.GetStrings(parameters, "principals");
        if (string.IsNullOrWhiteSpace(path))
        {
            return DiagnoseCheckResult.Failed(Kind, "params.path is required");
        }

        var isDirectory = Directory.Exists(path);
        if (!isDirectory && !File.Exists(path))
        {
            return new DiagnoseCheckResult
            {
                Kind = Kind,
                Ok = false,
                Detail = $"'{path}' does not exist",
                Evidence = new() { ["path"] = path, ["exists"] = false }
            };
        }

        var (exitCode, output) = await (runIcacls ?? RunIcaclsAsync)(path, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
        {
            return DiagnoseCheckResult.Failed(Kind, $"icacls exited with {exitCode}: {Trim(output, 300)}");
        }

        return Evaluate(path, isDirectory, principals, IcaclsParser.Parse(output, path));
    }

    internal DiagnoseCheckResult Evaluate(string path, bool isDirectory, IReadOnlyList<string> principals, IReadOnlyList<IcaclsEntry> entries)
    {
        var perPrincipal = new List<object>();
        var problems = new List<string>();
        foreach (var principal in principals)
        {
            var mine = entries.Where(e => IcaclsParser.Matches(e.Principal, principal)).ToList();
            var allows = mine.Where(e => !e.Deny).ToList();
            var denies = mine.Where(e => e.Deny).ToList();
            var best = allows.Select(e => e.Level).OrderBy(Rank).FirstOrDefault() ?? "none";
            var granted = allows.Any(e => IcaclsParser.GrantsReadExecute(e.Level));
            if (!granted)
            {
                problems.Add($"{principal}: no allow rule with Read & Execute (best: {best})");
            }

            if (denies.Count > 0)
            {
                problems.Add($"{principal}: DENY {string.Join(" / ", denies.Select(d => string.Join(",", d.Rights)))}");
            }

            perPrincipal.Add(new
            {
                principal,
                allowed = granted,
                level = best,
                deny = denies.Select(d => new { d.Principal, rights = d.Rights, d.Inherited }).ToList(),
                matched = mine.Select(e => e.Principal).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            });
        }

        var allDenies = entries.Where(e => e.Deny).ToList();
        return new DiagnoseCheckResult
        {
            Kind = Kind,
            Ok = problems.Count == 0,
            Detail = problems.Count == 0
                ? $"'{path}' exists; {(principals.Count == 0 ? "no principals asked" : "all principals have Read & Execute or more")}{(allDenies.Count > 0 ? $"; {allDenies.Count} DENY entr(y/ies) on the path" : "")}"
                : string.Join("; ", problems),
            Evidence = new()
            {
                ["path"] = path,
                ["exists"] = true,
                ["isDirectory"] = isDirectory,
                ["principals"] = perPrincipal,
                ["denyEntries"] = allDenies.Select(d => new { principal = d.Principal, rights = d.Rights, inherited = d.Inherited }).ToList(),
                ["entries"] = entries.Select(e => new { principal = e.Principal, type = e.Deny ? "deny" : "allow", level = e.Level, rights = e.Rights, flags = e.Flags, inherited = e.Inherited }).ToList()
            }
        };
    }

    private static int Rank(string level) => level switch
    {
        "full" => 0,
        "modify" => 1,
        "readExecute" => 2,
        "read" => 3,
        "write" => 4,
        "special" => 5,
        _ => 6
    };

    private static async Task<(int, string)> RunIcaclsAsync(string path, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(path); // listing only: no /grant, /deny, /remove, /reset, /setowner...
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("icacls did not start");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw;
        }

        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        return (process.ExitCode, process.ExitCode == 0 ? output : error + output);
    }

    private static string Trim(string text, int max) => text.Length > max ? text[..max] : text;
}

/// <summary>file {path} → exists, size, last modified.</summary>
public sealed class FileCheck : IDiagnoseCheck
{
    public string Kind => "file";

    public Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var path = DiagnoseJson.GetString(parameters, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            return Task.FromResult(DiagnoseCheckResult.Failed(Kind, "params.path is required"));
        }

        if (Directory.Exists(path))
        {
            var dir = new DirectoryInfo(path);
            return Task.FromResult(new DiagnoseCheckResult
            {
                Kind = Kind,
                Ok = true,
                Detail = $"'{path}' is a folder (modified {dir.LastWriteTimeUtc:u})",
                Evidence = new() { ["path"] = path, ["exists"] = true, ["isDirectory"] = true, ["modifiedAt"] = new DateTimeOffset(dir.LastWriteTimeUtc, TimeSpan.Zero) }
            });
        }

        var file = new FileInfo(path);
        if (!file.Exists)
        {
            return Task.FromResult(new DiagnoseCheckResult
            {
                Kind = Kind,
                Ok = false,
                Detail = $"'{path}' does not exist",
                Evidence = new() { ["path"] = path, ["exists"] = false }
            });
        }

        return Task.FromResult(new DiagnoseCheckResult
        {
            Kind = Kind,
            Ok = true,
            Detail = $"'{path}' exists, {file.Length} bytes, modified {file.LastWriteTimeUtc:u}",
            Evidence = new()
            {
                ["path"] = path,
                ["exists"] = true,
                ["isDirectory"] = false,
                ["sizeBytes"] = file.Length,
                ["modifiedAt"] = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero)
            }
        });
    }
}

/// <summary>eventLog {sinceMinutes} → the newest (max 20) Critical/Error events of the System and Application logs.</summary>
public sealed class EventLogCheck : IDiagnoseCheck
{
    public const int MaxEvents = 20;

    public string Kind => "eventLog";

    public Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var minutes = Math.Clamp(DiagnoseJson.GetInt(parameters, "sinceMinutes") ?? 60, 1, 7 * 24 * 60);
        var since = DateTime.UtcNow.AddMinutes(-minutes);
        var events = new List<(DateTime At, object Row)>();
        var errors = new List<string>();
        foreach (var log in new[] { "System", "Application" })
        {
            try
            {
                var xpath = string.Create(CultureInfo.InvariantCulture,
                    $"*[System[(Level=1 or Level=2) and TimeCreated[timediff(@SystemTime) <= {(long)TimeSpan.FromMinutes(minutes).TotalMilliseconds}]]]");
                using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, xpath) { ReverseDirection = true });
                for (var count = 0; count < MaxEvents; count++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var record = reader.ReadEvent();
                    if (record is null)
                    {
                        break;
                    }

                    var at = record.TimeCreated?.ToUniversalTime() ?? DateTime.MinValue;
                    if (at < since)
                    {
                        continue;
                    }

                    events.Add((at, new
                    {
                        log,
                        at = new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)),
                        source = record.ProviderName,
                        eventId = record.Id,
                        level = record.Level == 1 ? "critical" : "error",
                        message = Message(record)
                    }));
                }
            }
            catch (EventLogException ex)
            {
                errors.Add($"{log}: {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                errors.Add($"{log}: {ex.Message}");
            }
        }

        var newest = events.OrderByDescending(e => e.At).Take(MaxEvents).Select(e => e.Row).ToList();
        return Task.FromResult(new DiagnoseCheckResult
        {
            Kind = Kind,
            Ok = errors.Count > 0 && newest.Count == 0 ? null : newest.Count == 0,
            Detail = $"{newest.Count} error/critical event(s) in System + Application in the last {minutes} min{(errors.Count > 0 ? "; " + string.Join("; ", errors) : "")}",
            Evidence = new() { ["sinceMinutes"] = minutes, ["events"] = newest }
        });
    }

    private static string? Message(EventRecord record)
    {
        try
        {
            var text = record.FormatDescription();
            if (text is null)
            {
                return null;
            }

            text = text.Replace("\r", " ").Replace("\n", " ");
            return SecretRedactor.Redact(text.Length > 400 ? text[..400] : text);
        }
        catch (EventLogException)
        {
            return null;
        }
    }
}

/// <summary>process {name} → running instances: pid, cpu % (over 0.5 s), memory.</summary>
public sealed class ProcessCheck : IDiagnoseCheck
{
    public string Kind => "process";

    public async Task<DiagnoseCheckResult> RunAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var name = DiagnoseJson.GetString(parameters, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            return DiagnoseCheckResult.Failed(Kind, "params.name is required");
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        var processes = Process.GetProcessesByName(name);
        try
        {
            var first = processes.ToDictionary(p => p.Id, CpuTime);
            var started = Stopwatch.StartNew();
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            var elapsedMs = started.Elapsed.TotalMilliseconds;
            var rows = new List<object>();
            foreach (var p in processes)
            {
                var after = CpuTime(p);
                double? cpu = first[p.Id] is { } a && after is { } b && elapsedMs > 0
                    ? Math.Round(Math.Clamp((b - a).TotalMilliseconds / (elapsedMs * Environment.ProcessorCount) * 100, 0, 100), 1)
                    : null;
                rows.Add(new { pid = p.Id, cpuPercent = cpu, memoryMb = Memory(p), sessionId = Session(p) });
            }

            return new DiagnoseCheckResult
            {
                Kind = Kind,
                Ok = rows.Count > 0,
                Detail = rows.Count == 0 ? $"'{name}' is not running" : $"'{name}' is running ({rows.Count} process(es))",
                Evidence = new() { ["name"] = name, ["processes"] = rows }
            };
        }
        finally
        {
            foreach (var p in processes)
            {
                p.Dispose();
            }
        }
    }

    private static TimeSpan? CpuTime(Process p)
    {
        try
        {
            p.Refresh();
            return p.TotalProcessorTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static double? Memory(Process p)
    {
        try
        {
            return Math.Round(p.WorkingSet64 / 1024.0 / 1024.0, 1);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static int? Session(Process p)
    {
        try
        {
            return p.SessionId;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}

/// <summary>Read-only netapi32 calls (local accounts on this machine only).</summary>
internal static class NetApi
{
    public const uint UfAccountDisable = 0x0002;
    public const uint UfLockout = 0x0010;
    public const uint UfDontExpirePasswd = 0x10000;

    private const int NerrSuccess = 0;
    private const int NerrUserNotFound = 2221;
    private const int NerrGroupNotFound = 2220;
    private const int ErrorNoSuchAlias = 1376;
    private const int ErrorMoreData = 234;
    private const int MaxPreferredLength = -1;

    /// <summary>"SERVER\user" / ".\user" → "user" (only local accounts are looked up).</summary>
    public static string? LocalName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var slash = name.LastIndexOf('\\');
        return slash >= 0 ? name[(slash + 1)..] : name.Trim();
    }

    /// <summary>"sid:S-1-5-32-555" → the local (possibly localized) group name.</summary>
    public static string? ResolveGroupName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (name.StartsWith("sid:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var account = new SecurityIdentifier(name[4..]).Translate(typeof(NTAccount)).Value;
                return LocalName(account);
            }
            catch (SystemException)
            {
                // bad SID text / not mappable: look it up as typed
                return name;
            }
        }

        return LocalName(name);
    }

    /// <summary>null = no such user; otherwise its flags (and a non-zero error when it could not be read).</summary>
    public static (uint Flags, int Error)? GetUser(string username)
    {
        var rc = NetUserGetInfo(null, username, 1, out var buffer);
        try
        {
            if (rc == NerrUserNotFound)
            {
                return null;
            }

            if (rc != NerrSuccess || buffer == IntPtr.Zero)
            {
                return (0, rc);
            }

            // USER_INFO_1: name, password (always NULL on read), password_age, priv, home_dir, comment, flags, script_path.
            var info = Marshal.PtrToStructure<UserInfo1>(buffer);
            return (info.Flags, 0);
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                NetApiBufferFree(buffer);
            }
        }
    }

    public static List<string> GetUserLocalGroups(string username)
    {
        var groups = new List<string>();
        var rc = NetUserGetLocalGroups(null, username, 0, 1 /* LG_INCLUDE_INDIRECT */, out var buffer, MaxPreferredLength, out var read, out _);
        try
        {
            if (rc != NerrSuccess || buffer == IntPtr.Zero)
            {
                return groups;
            }

            var size = Marshal.SizeOf<IntPtr>();
            for (var i = 0; i < read; i++)
            {
                var namePtr = Marshal.ReadIntPtr(buffer, i * size);
                if (Marshal.PtrToStringUni(namePtr) is { } name)
                {
                    groups.Add(name);
                }
            }

            return groups;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                NetApiBufferFree(buffer);
            }
        }
    }

    public static (bool Exists, List<string> Members, int Error) GetGroupMembers(string group)
    {
        var members = new List<string>();
        var resume = IntPtr.Zero;
        int rc;
        do
        {
            rc = NetLocalGroupGetMembers(null, group, 3, out var buffer, MaxPreferredLength, out var read, out _, ref resume);
            try
            {
                if (rc is NerrGroupNotFound or ErrorNoSuchAlias)
                {
                    return (false, members, 0);
                }

                if (rc is not (NerrSuccess or ErrorMoreData))
                {
                    return (true, members, rc);
                }

                var size = Marshal.SizeOf<IntPtr>();
                for (var i = 0; i < read; i++)
                {
                    var namePtr = Marshal.ReadIntPtr(buffer, i * size);
                    if (Marshal.PtrToStringUni(namePtr) is { } name)
                    {
                        members.Add(name);
                    }
                }
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    NetApiBufferFree(buffer);
                }
            }
        }
        while (rc == ErrorMoreData && members.Count < 5000);

        return (true, members, 0);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1
    {
        public IntPtr Name;
        public IntPtr Password;
        public uint PasswordAge;
        public uint Priv;
        public IntPtr HomeDir;
        public IntPtr Comment;
        public uint Flags;
        public IntPtr ScriptPath;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? server, string username, int level, out IntPtr buffer);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetLocalGroups(string? server, string username, int level, int flags, out IntPtr buffer, int prefMaxLen, out int entriesRead, out int totalEntries);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string? server, string group, int level, out IntPtr buffer, int prefMaxLen, out int entriesRead, out int totalEntries, ref IntPtr resumeHandle);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
