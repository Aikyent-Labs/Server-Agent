using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace CloudOrc.ControlAgent.DriveGuard;

/// <summary>
/// The few Windows facts and changes the Drive Guard needs. Native calls only (no PowerShell, no WMI - WMI is
/// blocked in the agent service context). Abstracted so the engine is tested without touching real disks.
/// </summary>
public interface IDriveGuardPlatform
{
    /// <summary>Letters of real local volumes (fixed / removable), never SUBST or network letters.</summary>
    IReadOnlyList<char> RealVolumes();

    /// <summary>Machine-wide SUBST letters visible to every session: letter -> target folder.</summary>
    IReadOnlyDictionary<char, string> MachineSubst();

    /// <summary>SID of a local Windows account, null when it does not exist on this server.</summary>
    string? ResolveSid(string username);

    /// <summary>The volume root carries a Deny with execute/traverse for this SID (what hides it from Tally).</summary>
    bool HasDeny(string path, string sid);

    /// <summary>Root-only (not inherited) Deny ReadAndExecute for the SID - the same ACE as `icacls X:\ /deny *SID:(RX)`.</summary>
    void AddDeny(string path, string sid);

    /// <summary>Removes every Deny ACE of the SID on the path (its own drive must stay visible).</summary>
    void RemoveDeny(string path, string sid);

    /// <summary>`subst X: /d` for a machine-wide letter.</summary>
    bool RemoveMachineSubst(char letter);

    bool DirectoryExists(string path);

    /// <summary>
    /// Data= of every tally.ini under &lt;workspace&gt;\TallyPrime (depth 2): true = all on the virtual letter,
    /// false = at least one points elsewhere (physical path), null = no tally.ini found.
    /// </summary>
    bool? TallyDataOnVirtual(string workspaceRoot, char virtualLetter);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsDriveGuardPlatform(DriveGuardStorage storage) : IDriveGuardPlatform
{
    private const uint DriveRemovable = 2;
    private const uint DriveFixed = 3;
    private const uint DddRemoveDefinition = 0x2;
    private const string DosPrefix = @"\??\";

    public IReadOnlyList<char> RealVolumes()
    {
        var result = new List<char>();
        var mask = GetLogicalDrives();
        for (var i = 0; i < 26; i++)
        {
            if ((mask & (1u << i)) == 0)
            {
                continue;
            }

            var letter = (char)('A' + i);
            if (QueryTarget(letter) is { } target && target.StartsWith(DosPrefix, StringComparison.Ordinal))
            {
                continue; // SUBST: a folder, never a volume
            }

            var type = GetDriveType(letter + @":\");
            if (type is DriveFixed or DriveRemovable)
            {
                result.Add(letter);
            }
        }

        return result;
    }

    public IReadOnlyDictionary<char, string> MachineSubst()
    {
        var result = new Dictionary<char, string>();
        for (var letter = 'A'; letter <= 'Z'; letter++)
        {
            if (QueryTarget(letter) is { } target && target.StartsWith(DosPrefix, StringComparison.Ordinal))
            {
                var path = target[DosPrefix.Length..].TrimEnd('\\');
                if (path.Length > 0)
                {
                    result[letter] = path;
                }
            }
        }

        return result;
    }

    public string? ResolveSid(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        foreach (var name in new[] { $@"{Environment.MachineName}\{username}", username })
        {
            try
            {
                var sid = (SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier));
                return sid.Value;
            }
            catch (IdentityNotMappedException)
            {
            }
            catch (SystemException)
            {
            }
        }

        return null;
    }

    public bool HasDeny(string path, string sid)
    {
        var security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);
        var target = new SecurityIdentifier(sid);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Deny
                && rule.IdentityReference is SecurityIdentifier s && s.Equals(target)
                && (rule.FileSystemRights & FileSystemRights.ExecuteFile) != 0)
            {
                return true;
            }
        }

        return false;
    }

    public void AddDeny(string path, string sid)
    {
        var dir = new DirectoryInfo(path);
        var security = dir.GetAccessControl(AccessControlSections.Access);
        storage.BackupAcl(path, security.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(sid),
            FileSystemRights.ReadAndExecute,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Deny));
        dir.SetAccessControl(security);
    }

    public void RemoveDeny(string path, string sid)
    {
        var dir = new DirectoryInfo(path);
        var security = dir.GetAccessControl(AccessControlSections.Access);
        storage.BackupAcl(path, security.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        security.RemoveAccessRuleAll(new FileSystemAccessRule(
            new SecurityIdentifier(sid),
            FileSystemRights.ReadAndExecute,
            AccessControlType.Deny));
        dir.SetAccessControl(security);
    }

    public bool RemoveMachineSubst(char letter) => DefineDosDevice(DddRemoveDefinition, $"{letter}:", null);

    public bool DirectoryExists(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool? TallyDataOnVirtual(string workspaceRoot, char virtualLetter)
    {
        var tallyRoot = Path.Combine(workspaceRoot, "TallyPrime");
        if (!DirectoryExists(tallyRoot))
        {
            return null;
        }

        var inis = new List<string>();
        CollectTallyIni(tallyRoot, 0, inis);
        if (inis.Count == 0)
        {
            return null;
        }

        foreach (var ini in inis)
        {
            var data = ReadDataLine(ini);
            if (data is null || !data.StartsWith(virtualLetter + ":", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static void CollectTallyIni(string dir, int depth, List<string> found)
    {
        if (found.Count >= 20)
        {
            return;
        }

        try
        {
            var ini = Path.Combine(dir, "tally.ini");
            if (File.Exists(ini))
            {
                found.Add(ini);
            }

            if (depth >= 2)
            {
                return;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                {
                    continue; // never follow junctions out of the workspace
                }

                CollectTallyIni(sub, depth + 1, found);
            }
        }
        catch (Exception)
        {
            // unreadable folder: skip
        }
    }

    private static string? ReadDataLine(string iniPath)
    {
        try
        {
            foreach (var raw in File.ReadLines(iniPath, Encoding.UTF8).Take(400))
            {
                var line = raw.Trim();
                var eq = line.IndexOf('=');
                if (eq <= 0 || !line[..eq].Trim().Equals("Data", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return line[(eq + 1)..].Trim().Trim('"');
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    private static string? QueryTarget(char letter)
    {
        var buffer = new StringBuilder(2048);
        return QueryDosDevice($"{letter}:", buffer, buffer.Capacity) > 0 ? buffer.ToString() : null;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetLogicalDrives();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveType(string rootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string deviceName, StringBuilder targetPath, int max);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DefineDosDevice(uint flags, string deviceName, string? targetPath);
}
