using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Provisioning.Steps;

namespace CloudOrc.ControlAgent.Provisioning;

public sealed record AccountResult(bool Ok, string? Error = null, int Code = 0)
{
    public static readonly AccountResult Success = new(true);
}

/// <summary>
/// Local users and groups. The Windows implementation calls the NetAPI (netapi32) - the same API that
/// "net user" / "net localgroup" use - so it behaves the same on Server 2012, 2012 R2, 2016, 2019, 2022 and
/// 2025 (Get-LocalUser / Add-LocalGroupMember do not exist on 2012). Interface for tests.
/// </summary>
public interface ILocalAccounts
{
    bool UserExists(string username);

    AccountResult CreateUser(string username, string? password, string? fullName, string? description, bool passwordNeverExpires, bool userCannotChangePassword);

    AccountResult SetPassword(string username, string password);

    /// <summary>Enable/disable + password flags, keeping every other flag as it is.</summary>
    /// <summary>null = leave that option as it is.</summary>
    AccountResult SetFlags(string username, bool? enable, bool? passwordNeverExpires, bool? userCannotChangePassword);

    AccountResult SetFullName(string username, string fullName);

    bool GroupExists(string group);

    AccountResult CreateGroup(string group, string? description);

    /// <summary>"sid:S-1-5-32-555" -> the built-in group's local name (in the OS language); a plain name is returned as is.</summary>
    string? ResolveGroupName(string groupOrSid);

    /// <summary>Adds the user; already a member counts as success.</summary>
    AccountResult AddUserToGroup(string group, string username);
}

/// <summary>user.ensure: create the Windows user, or bring an existing one to the wanted password / flags.</summary>
public sealed class UserEnsureStep(ILocalAccounts accounts) : IStepExecutor
{
    public string Kind => ProvisioningStepKinds.UserEnsure;

    public Task<StepOutcome> ExecuteAsync(StepContext context, CancellationToken cancellationToken)
    {
        var p = ProvisioningSpecValidator.Parse<UserEnsureParameters>(context.Step)!;
        var name = p.Username!;
        var existed = accounts.UserExists(name);

        if (existed && p.FailIfExists && context.Attempt == 1)
        {
            // Only on the first attempt: on a retry the account may be the one THIS step created.
            return Task.FromResult(StepOutcome.Fail("USER_ALREADY_EXISTS", $"Windows user {name} already exists on this server.", retryable: false));
        }

        if (!existed)
        {
            if (string.IsNullOrEmpty(p.Password))
            {
                // Never create an account without a password.
                return Task.FromResult(StepOutcome.Fail(ProvisioningReasonCodes.SpecInvalid, $"A password is required to create Windows user {name}.", retryable: false));
            }

            var created = accounts.CreateUser(name, p.Password, p.FullName, p.Description, p.PasswordNeverExpires ?? false, p.UserCannotChangePassword ?? false);
            if (!created.Ok)
            {
                return Task.FromResult(Failure($"Could not create Windows user {name}", created));
            }
        }
        else if (p.ResetPasswordIfExists && !string.IsNullOrEmpty(p.Password))
        {
            var pw = accounts.SetPassword(name, p.Password);
            if (!pw.Ok)
            {
                return Task.FromResult(Failure($"Could not set the password of {name}", pw));
            }
        }

        var flags = accounts.SetFlags(name, p.Enable ?? (existed ? null : true), p.PasswordNeverExpires, p.UserCannotChangePassword);
        if (!flags.Ok)
        {
            return Task.FromResult(Failure($"Could not update account options of {name}", flags));
        }

        if (existed && !string.IsNullOrEmpty(p.FullName))
        {
            accounts.SetFullName(name, p.FullName); // cosmetic: never fails the step
        }

        return Task.FromResult(StepOutcome.Ok(existed ? $"Windows user {name} updated." : $"Windows user {name} created."));
    }

    internal static StepOutcome Failure(string what, AccountResult result) =>
        StepOutcome.Fail(ProvisioningReasonCodes.StepError, $"{what}: {result.Error}",
            // Password policy / invalid name / access denied will not fix themselves.
            retryable: result.Code is not (2245 or 2226 or 5 or 1315 or 2224));
}

/// <summary>group.ensure: the customer's local group (CC_...) exists.</summary>
public sealed class GroupEnsureStep(ILocalAccounts accounts) : IStepExecutor
{
    public string Kind => ProvisioningStepKinds.GroupEnsure;

    public Task<StepOutcome> ExecuteAsync(StepContext context, CancellationToken cancellationToken)
    {
        var p = ProvisioningSpecValidator.Parse<GroupEnsureParameters>(context.Step)!;
        if (accounts.GroupExists(p.Name!))
        {
            return Task.FromResult(StepOutcome.Ok($"Group {p.Name} already exists."));
        }

        var result = accounts.CreateGroup(p.Name!, p.Description);
        return Task.FromResult(result.Ok ? StepOutcome.Ok($"Group {p.Name} created.") : UserEnsureStep.Failure($"Could not create group {p.Name}", result));
    }
}

/// <summary>group.add-member: the user goes into exactly the groups it goes into today (built-in sign-in group S-1-5-32-555, CC_...).</summary>
public sealed class GroupAddMemberStep(ILocalAccounts accounts) : IStepExecutor
{
    public string Kind => ProvisioningStepKinds.GroupAddMember;

    public Task<StepOutcome> ExecuteAsync(StepContext context, CancellationToken cancellationToken)
    {
        var p = ProvisioningSpecValidator.Parse<GroupAddMemberParameters>(context.Step)!;
        var done = new List<string>();
        foreach (var spec in p.Groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = accounts.ResolveGroupName(spec);
            if (group is null)
            {
                return Task.FromResult(StepOutcome.Fail(ProvisioningReasonCodes.StepError, $"Group {spec} was not found on this server."));
            }

            var result = accounts.AddUserToGroup(group, p.Username!);
            if (!result.Ok)
            {
                return Task.FromResult(UserEnsureStep.Failure($"Could not add {p.Username} to {group}", result));
            }

            done.Add(group);
        }

        return Task.FromResult(StepOutcome.Ok($"{p.Username} is in: {string.Join(", ", done)}."));
    }
}

/// <summary>netapi32 implementation (Windows only).</summary>
[SupportedOSPlatform("windows")]
public sealed class NetApiLocalAccounts : ILocalAccounts
{
    private const int NerrSuccess = 0;
    private const int NerrUserNotFound = 2221;
    private const int NerrGroupNotFound = 2220;
    private const int ErrorNoSuchAlias = 1376;
    private const int ErrorMemberInAlias = 1378;
    private const int NerrUserExists = 2224;
    private const int NerrGroupExists = 2223;
    private const int ErrorAliasExists = 1379;

    private const uint UfScript = 0x0001;
    private const uint UfAccountDisable = 0x0002;
    private const uint UfPasswdCantChange = 0x0040;
    private const uint UfNormalAccount = 0x0200;
    private const uint UfDontExpirePasswd = 0x10000;
    private const uint UserPrivUser = 1;

    public bool UserExists(string username)
    {
        var rc = NetUserGetInfo(null, username, 1, out var buffer);
        Free(buffer);
        return rc == NerrSuccess;
    }

    public AccountResult CreateUser(string username, string? password, string? fullName, string? description, bool passwordNeverExpires, bool userCannotChangePassword)
    {
        var flags = UfScript | UfNormalAccount;
        if (passwordNeverExpires)
        {
            flags |= UfDontExpirePasswd;
        }

        if (userCannotChangePassword)
        {
            flags |= UfPasswdCantChange;
        }

        var info = new UserInfo1
        {
            Name = username,
            Password = password ?? string.Empty,
            Priv = UserPrivUser,
            Comment = description,
            Flags = flags
        };
        var rc = NetUserAdd(null, 1, ref info, out _);
        if (rc == NerrUserExists)
        {
            return AccountResult.Success; // created by an earlier attempt that did not report back
        }

        if (rc != NerrSuccess)
        {
            return Error(rc);
        }

        if (!string.IsNullOrEmpty(fullName))
        {
            SetFullName(username, fullName);
        }

        return AccountResult.Success;
    }

    public AccountResult SetPassword(string username, string password)
    {
        var info = new UserInfo1003 { Password = password };
        var rc = NetUserSetInfo1003(null, username, 1003, ref info, out _);
        return rc == NerrSuccess ? AccountResult.Success : Error(rc);
    }

    public AccountResult SetFlags(string username, bool? enable, bool? passwordNeverExpires, bool? userCannotChangePassword)
    {
        if (enable is null && passwordNeverExpires is null && userCannotChangePassword is null)
        {
            return AccountResult.Success;
        }

        var rc = NetUserGetInfo(null, username, 1, out var buffer);
        if (rc != NerrSuccess)
        {
            Free(buffer);
            return Error(rc);
        }

        uint current;
        try
        {
            current = Marshal.PtrToStructure<UserInfo1>(buffer).Flags;
        }
        finally
        {
            Free(buffer);
        }

        var wanted = current | UfScript;
        if (enable is { } en)
        {
            wanted = en ? wanted & ~UfAccountDisable : wanted | UfAccountDisable;
        }

        if (passwordNeverExpires is { } never)
        {
            wanted = never ? wanted | UfDontExpirePasswd : wanted & ~UfDontExpirePasswd;
        }

        if (userCannotChangePassword is { } cannot)
        {
            wanted = cannot ? wanted | UfPasswdCantChange : wanted & ~UfPasswdCantChange;
        }
        if (wanted == current)
        {
            return AccountResult.Success;
        }

        var info = new UserInfo1008 { Flags = wanted };
        rc = NetUserSetInfo1008(null, username, 1008, ref info, out _);
        return rc == NerrSuccess ? AccountResult.Success : Error(rc);
    }

    public AccountResult SetFullName(string username, string fullName)
    {
        var info = new UserInfo1011 { FullName = fullName };
        var rc = NetUserSetInfo1011(null, username, 1011, ref info, out _);
        return rc == NerrSuccess ? AccountResult.Success : Error(rc);
    }

    public bool GroupExists(string group)
    {
        var rc = NetLocalGroupGetInfo(null, group, 1, out var buffer);
        Free(buffer);
        return rc == NerrSuccess;
    }

    public AccountResult CreateGroup(string group, string? description)
    {
        var info = new LocalGroupInfo1 { Name = group, Comment = description };
        var rc = NetLocalGroupAdd(null, 1, ref info, out _);
        return rc is NerrSuccess or NerrGroupExists or ErrorAliasExists ? AccountResult.Success : Error(rc);
    }

    public string? ResolveGroupName(string groupOrSid)
    {
        if (!groupOrSid.StartsWith("sid:", StringComparison.OrdinalIgnoreCase))
        {
            return groupOrSid;
        }

        try
        {
            var account = (NTAccount)new SecurityIdentifier(groupOrSid[4..]).Translate(typeof(NTAccount));
            var value = account.Value;
            var slash = value.IndexOf('\\');
            return slash >= 0 ? value[(slash + 1)..] : value;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SystemException)
        {
            return null;
        }
    }

    public AccountResult AddUserToGroup(string group, string username)
    {
        var member = new LocalGroupMembersInfo3 { DomainAndName = $"{Environment.MachineName}\\{username}" };
        var rc = NetLocalGroupAddMembers(null, group, 3, ref member, 1);
        return rc is NerrSuccess or ErrorMemberInAlias ? AccountResult.Success
            : rc is NerrGroupNotFound or ErrorNoSuchAlias ? new AccountResult(false, $"group {group} not found", rc)
            : Error(rc);
    }

    private static AccountResult Error(int code) => new(false, Describe(code), code);

    private static string Describe(int code) => code switch
    {
        5 => "access denied (the agent must run as SYSTEM / Administrator)",
        NerrUserNotFound => "user not found",
        NerrUserExists => "user already exists",
        2226 => "this operation is only allowed on the primary domain controller",
        2245 => "the password does not meet the server's password policy (length / complexity / history)",
        1315 => "invalid account name",
        ErrorNoSuchAlias or NerrGroupNotFound => "group not found",
        _ => new System.ComponentModel.Win32Exception(code).Message + $" (code {code})"
    };

    private static void Free(IntPtr buffer)
    {
        if (buffer != IntPtr.Zero)
        {
            NetApiBufferFree(buffer);
        }
    }

    // ------------------------------------------------------------------ interop

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1
    {
        public string Name;
        public string? Password;
        public uint PasswordAge;
        public uint Priv;
        public string? HomeDir;
        public string? Comment;
        public uint Flags;
        public string? ScriptPath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1003
    {
        public string Password;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UserInfo1008
    {
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1011
    {
        public string FullName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LocalGroupInfo1
    {
        public string Name;
        public string? Comment;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LocalGroupMembersInfo3
    {
        public string DomainAndName;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? server, string username, int level, out IntPtr buffer);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserAdd(string? server, int level, ref UserInfo1 info, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "NetUserSetInfo")]
    private static extern int NetUserSetInfo1003(string? server, string username, int level, ref UserInfo1003 info, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "NetUserSetInfo")]
    private static extern int NetUserSetInfo1008(string? server, string username, int level, ref UserInfo1008 info, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "NetUserSetInfo")]
    private static extern int NetUserSetInfo1011(string? server, string username, int level, ref UserInfo1011 info, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetInfo(string? server, string group, int level, out IntPtr buffer);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupAdd(string? server, int level, ref LocalGroupInfo1 info, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupAddMembers(string? server, string group, int level, ref LocalGroupMembersInfo3 members, int count);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
