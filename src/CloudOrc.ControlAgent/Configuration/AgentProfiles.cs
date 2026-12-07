using System.Text.Json;
using CloudOrc.ControlAgent.Enrollment;

namespace CloudOrc.ControlAgent.Configuration;

/// <summary>
/// What this install of the Control Agent is for. <see cref="Server"/> (default) = a CloudOrc server: provisioning
/// scripts, backup, Remote Workspace, hosted Tally connectors. <see cref="TallyLocal"/> = "CloudOrc Tally Agent" on a
/// customer's own PC (installed by CloudOrcTallySetup.exe): only the typed Tally gateway + inventory watcher run; no
/// PowerShell, no local command files, no backup / sync / workspace / hosted connectors.
/// The profile lives in {DataDirectory}\profile.json (written by the installer via `set-profile`), outside {app}
/// so upgrades and the signed updater keep it.
/// </summary>
public static class AgentProfiles
{
    public const string Server = "Server";
    public const string TallyLocal = "TallyLocal";

    public const string FileName = "profile.json";
    public const string ConfigKey = ControlAgentOptions.SectionName + ":Profile";

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, FileName);

    public static bool IsTallyLocal(string? profile) =>
        string.Equals(profile?.Trim(), TallyLocal, StringComparison.OrdinalIgnoreCase);

    /// <summary>"server" / "tallylocal" (any case) → canonical name; anything else → null.</summary>
    public static string? Normalize(string? profile)
    {
        var p = profile?.Trim();
        if (string.Equals(p, Server, StringComparison.OrdinalIgnoreCase)) return Server;
        if (string.Equals(p, TallyLocal, StringComparison.OrdinalIgnoreCase)) return TallyLocal;
        return null;
    }

    /// <summary>
    /// Settings forced for <see cref="TallyLocal"/>. Added as the LAST configuration source, so neither appsettings.json
    /// nor a stray override can switch PowerShell or the server features back on for a customer PC.
    /// The CPU limits are lower than on a server: the customer works on this PC.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> TallyLocalOverrides() => new Dictionary<string, string?>
    {
        [ControlAgentOptions.SectionName + ":PowerShellExecEnabled"] = "false",
        [ControlAgentOptions.SectionName + ":LocalFileModeEnabled"] = "false",
        [BackupOptions.SectionName + ":Enabled"] = "false",
        [Sync.SyncOptions.SectionName + ":Enabled"] = "false",
        [Tally.TallyOptions.SectionName + ":Enabled"] = "false",
        [Tally.TallyGatewayOptions.SectionName + ":Enabled"] = "true",
        [Tally.TallyGatewayOptions.SectionName + ":InventoryEnabled"] = "true",
        [Tally.TallyGatewayOptions.SectionName + ":CpuSoftLimitPercent"] = "70",
        [Tally.TallyGatewayOptions.SectionName + ":CpuHardLimitPercent"] = "85",
    };

    public static void Write(string dataDirectory, string profile)
    {
        var canonical = Normalize(profile) ?? throw new ArgumentException($"Unknown profile '{profile}'.", nameof(profile));
        Directory.CreateDirectory(dataDirectory);
        var json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [ControlAgentOptions.SectionName] = new Dictionary<string, string> { ["Profile"] = canonical }
        }, new JsonSerializerOptions { WriteIndented = true });
        var path = PathFor(dataDirectory);
        File.WriteAllText(path + ".tmp", json);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>The profile recorded in profile.json, or null when there is none / it is unreadable.</summary>
    public static string? TryRead(string dataDirectory)
    {
        try
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty(ControlAgentOptions.SectionName, out var section)
                && section.TryGetProperty("Profile", out var p) && p.ValueKind == JsonValueKind.String
                ? Normalize(p.GetString())
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// `set-profile Server|TallyLocal` (installer). Exit 0 = written, 2 = bad argument.
    /// `get-profile` prints the current profile (Server when none was written) - the Tally installer uses it to refuse
    /// to turn an existing CloudOrc server install into a Tally-only agent.
    /// </summary>
    public static int RunCommandLine(string[] args, string dataDirectory)
    {
        if (string.Equals(args[0], "get-profile", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(TryRead(dataDirectory) ?? Server);
            return 0;
        }

        var profile = args.Length > 1 ? Normalize(args[1]) : null;
        if (profile is null)
        {
            Console.Error.WriteLine("Usage: CloudOrc.ControlAgent.exe set-profile Server|TallyLocal");
            return EnrollmentCommandLine.ExitCodeInvalidArgumentsValue;
        }

        Write(dataDirectory, profile);
        Console.WriteLine($"Profile saved: {profile}");
        return 0;
    }
}
