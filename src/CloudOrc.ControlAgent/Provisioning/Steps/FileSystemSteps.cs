using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Provisioning.Steps;

namespace CloudOrc.ControlAgent.Provisioning;

/// <summary>folder.ensure: creates every folder (and parents). Existing folders are fine.</summary>
public sealed class FolderEnsureStep : IStepExecutor
{
    public string Kind => ProvisioningStepKinds.FolderEnsure;

    public Task<StepOutcome> ExecuteAsync(StepContext context, CancellationToken cancellationToken)
    {
        var p = ProvisioningSpecValidator.Parse<FolderEnsureParameters>(context.Step)!;
        var created = 0;
        foreach (var path in p.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var drive = Path.GetPathRoot(path);
            if (drive is null || !Directory.Exists(drive))
            {
                return Task.FromResult(StepOutcome.Fail(ProvisioningReasonCodes.StepError, $"Drive {drive} does not exist on this server.", retryable: false));
            }

            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
                created++;
            }
        }

        return Task.FromResult(StepOutcome.Ok($"{p.Paths.Count} folder(s) ready ({created} created)."));
    }
}

/// <summary>Shared ACL helpers (same rights as icacls R / RX / M / F with (OI)(CI)).</summary>
public static class NativeAcl
{
    public static FileSystemRights? ParseRights(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "read" or "r" => FileSystemRights.Read | FileSystemRights.Synchronize,
        "readexecute" or "rx" => FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
        "modify" or "m" => FileSystemRights.Modify | FileSystemRights.Synchronize,
        "fullcontrol" or "f" => FileSystemRights.FullControl,
        _ => null
    };

    /// <summary>"sid:S-1-..." / "NAME" / "MACHINE\NAME" / "BUILTIN\NAME" to a SID; null when it does not exist.</summary>
    [SupportedOSPlatform("windows")]
    public static SecurityIdentifier? ResolveIdentity(string identity)
    {
        var value = identity.Trim();
        try
        {
            if (value.StartsWith("sid:", StringComparison.OrdinalIgnoreCase))
            {
                return new SecurityIdentifier(value[4..]);
            }

            return (SecurityIdentifier)new NTAccount(value).Translate(typeof(SecurityIdentifier));
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SystemException)
        {
            return null;
        }
    }
}

/// <summary>
/// acl.grant: adds one allow rule for an account/group on a folder. Idempotent: when an equal or stronger rule
/// already exists nothing is written. Optional: cut inheritance (keeping copies) and drop explicit rules of
/// other identities first. Uses the .NET ACL API directly - no icacls / Set-Acl process per folder.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AclGrantStep : IStepExecutor
{
    public string Kind => ProvisioningStepKinds.AclGrant;

    public Task<StepOutcome> ExecuteAsync(StepContext context, CancellationToken cancellationToken)
    {
        var p = ProvisioningSpecValidator.Parse<AclGrantParameters>(context.Step)!;
        var dir = new DirectoryInfo(p.Path!);
        if (!dir.Exists)
        {
            return Task.FromResult(StepOutcome.Fail(ProvisioningReasonCodes.StepError, $"Folder {p.Path} does not exist.", retryable: false));
        }

        var sid = NativeAcl.ResolveIdentity(p.Identity!);
        if (sid is null)
        {
            // A just-created account can take a moment to resolve: retryable.
            return Task.FromResult(StepOutcome.Fail(ProvisioningReasonCodes.StepError, $"Account or group '{p.Identity}' was not found on this server."));
        }

        var rights = NativeAcl.ParseRights(p.Rights)!.Value;
        var inheritance = p.Inherit ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;

        var security = dir.GetAccessControl(AccessControlSections.Access);
        var changed = false;

        if (p.DisableInheritance && !security.AreAccessRulesProtected)
        {
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            dir.SetAccessControl(security);
            security = dir.GetAccessControl(AccessControlSections.Access); // inherited rules are now explicit copies
            changed = true;
        }

        foreach (var remove in p.RemoveIdentities ?? [])
        {
            var removeSid = NativeAcl.ResolveIdentity(remove);
            if (removeSid is not null && !removeSid.Equals(sid))
            {
                security.PurgeAccessRules(removeSid);
                changed = true;
            }
        }

        if (!HasRule(security, sid, rights, inheritance))
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, rights, inheritance, PropagationFlags.None, AccessControlType.Allow));
            changed = true;
        }

        if (changed)
        {
            dir.SetAccessControl(security);
        }

        return Task.FromResult(StepOutcome.Ok(changed ? $"Access for {p.Identity} set on {p.Path}." : $"Access for {p.Identity} on {p.Path} was already correct."));
    }

    private static bool HasRule(DirectorySecurity security, SecurityIdentifier sid, FileSystemRights rights, InheritanceFlags inheritance)
    {
        // Explicit entries only: icacls /grant always writes an explicit entry, even when a parent already grants it.
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow
                && sid.Equals(rule.IdentityReference)
                && (rule.FileSystemRights & rights) == rights
                && (rule.InheritanceFlags & inheritance) == inheritance
                && rule.PropagationFlags == PropagationFlags.None)
            {
                return true;
            }
        }

        return false;
    }
}

public static class NativeDisk
{
    /// <summary>"E", "e:", "E:\" -> "E:\"; null when not a drive letter.</summary>
    public static string? NormalizeDrive(string? drive)
    {
        var value = drive?.Trim().TrimEnd('\\').TrimEnd(':');
        return value is { Length: 1 } && char.IsAsciiLetter(value[0]) ? $"{char.ToUpperInvariant(value[0])}:\\" : null;
    }
}

/// <summary>disk.check: stop early with "E: has 400 MB free" instead of failing half way through an install.</summary>
public sealed class DiskCheckStep : IStepExecutor
{
    public string Kind => ProvisioningStepKinds.DiskCheck;

    public Task<StepOutcome> ExecuteAsync(StepContext context, CancellationToken cancellationToken)
    {
        var p = ProvisioningSpecValidator.Parse<DiskCheckParameters>(context.Step)!;
        var root = NativeDisk.NormalizeDrive(p.Drive)!;
        var drive = new DriveInfo(root);
        if (!drive.IsReady)
        {
            return Task.FromResult(StepOutcome.Fail(ProvisioningReasonCodes.StepError, $"Drive {root} is not available on this server.", retryable: false));
        }

        var freeMb = drive.AvailableFreeSpace / (1024 * 1024);
        return Task.FromResult(freeMb >= p.MinFreeMb
            ? StepOutcome.Ok($"Drive {root} has {freeMb} MB free.", resultValue: freeMb.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : StepOutcome.Fail(ProvisioningReasonCodes.DiskLow, $"Drive {root} has only {freeMb} MB free; {p.MinFreeMb} MB needed.", retryable: false));
    }
}

/// <summary>
/// installer.cache: keeps one verified copy of an installer on the server (cache\&lt;sha256&gt;\file).
/// First job copies + checks SHA-256; later jobs find it ready instantly. A wrong or half-copied file is
/// never used. The cached path is the step's result: scripts use it as {{step:KEY}}.
/// </summary>
public sealed class InstallerCacheStep : IStepExecutor
{
    public string Kind => ProvisioningStepKinds.InstallerCache;

    public async Task<StepOutcome> ExecuteAsync(StepContext context, CancellationToken cancellationToken)
    {
        var p = ProvisioningSpecValidator.Parse<InstallerCacheParameters>(context.Step)!;
        var expected = p.Sha256!.ToLowerInvariant();
        var fileName = p.FileName ?? Path.GetFileName(p.Source!);
        var folder = Path.Combine(context.WorkDirectory, "installer-cache", expected);
        var target = Path.Combine(folder, fileName);

        if (File.Exists(target) && string.Equals(await HashAsync(target, cancellationToken).ConfigureAwait(false), expected, StringComparison.Ordinal))
        {
            return StepOutcome.Ok($"Installer already cached ({fileName}).", resultValue: target);
        }

        if (!File.Exists(p.Source))
        {
            return StepOutcome.Fail(ProvisioningReasonCodes.StepError, $"Installer source {p.Source} was not found.");
        }

        Directory.CreateDirectory(folder);
        var temp = target + ".partial";
        await using (var source = new FileStream(p.Source!, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
        await using (var destination = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
        {
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        }

        var actual = await HashAsync(temp, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            File.Delete(temp);
            return StepOutcome.Fail(ProvisioningReasonCodes.HashMismatch,
                $"Installer {fileName} does not match its expected checksum (got {actual[..12]}..., want {expected[..12]}...).");
        }

        File.Move(temp, target, overwrite: true);
        return StepOutcome.Ok($"Installer cached ({fileName}).", resultValue: target);
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }
}
