using System.Text;
using System.Text.Json;
using CloudOrc.Agent.Contracts.DriveGuard;

namespace CloudOrc.ControlAgent.DriveGuard;

/// <summary>
/// %ProgramData%\CloudOrc\DriveGuard: the last policy from CloudOrc (so the guard keeps working when the backend
/// is unreachable) and a backup of every drive-root ACL before the guard changes it (rollback = restore the SDDL:
/// `Set-Acl` with `SetSecurityDescriptorSddlForm`).
/// </summary>
public sealed class DriveGuardStorage
{
    private const int MaxBackups = 200;
    private readonly object _gate = new();

    public DriveGuardStorage(string? root = null)
    {
        Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CloudOrc", "DriveGuard");
    }

    public string Root { get; }

    public string PolicyPath => Path.Combine(Root, "policy.json");

    public string BackupDirectory => Path.Combine(Root, "acl-backup");

    public DriveGuardPolicy? LoadPolicy()
    {
        try
        {
            if (!File.Exists(PolicyPath))
            {
                return null;
            }

            return JsonSerializer.Deserialize<DriveGuardPolicy>(File.ReadAllText(PolicyPath, Encoding.UTF8), DriveGuardProtocol.JsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void SavePolicy(DriveGuardPolicy policy)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(Root);
            var temp = PolicyPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(policy, DriveGuardProtocol.JsonOptions), Encoding.UTF8);
            File.Move(temp, PolicyPath, overwrite: true);
        }
    }

    /// <summary>One file per change: "&lt;path&gt;" line + SDDL line. Oldest files beyond 200 are removed.</summary>
    public void BackupAcl(string path, string sddl)
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(BackupDirectory);
                var safe = new string(path.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
                if (safe.Length > 60)
                {
                    safe = safe[..60];
                }

                var file = Path.Combine(BackupDirectory, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}_{safe}.sddl");
                File.WriteAllText(file, path + Environment.NewLine + sddl + Environment.NewLine, Encoding.UTF8);
                var all = new DirectoryInfo(BackupDirectory).GetFiles("*.sddl").OrderByDescending(f => f.Name).ToList();
                foreach (var old in all.Skip(MaxBackups))
                {
                    old.Delete();
                }
            }
        }
        catch (Exception)
        {
            // a backup failure never blocks the fix; the change itself is logged by the guard
        }
    }
}
