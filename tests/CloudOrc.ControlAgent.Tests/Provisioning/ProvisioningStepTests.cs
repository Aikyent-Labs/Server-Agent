using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Provisioning;
using CloudOrc.ControlAgent.Provisioning.Steps;
using Microsoft.Extensions.Logging.Abstractions;
using static CloudOrc.ControlAgent.Tests.Provisioning.ProvisioningTestKit;

namespace CloudOrc.ControlAgent.Tests.Provisioning;

public sealed class ProvisioningStepTests
{
    private static StepContext Context(ProvisioningStepSpec step, string workDirectory, int attempt = 1, Dictionary<string, string>? results = null) => new()
    {
        JobId = "job-1",
        Step = step,
        Attempt = attempt,
        WorkDirectory = workDirectory,
        StepResults = results ?? new Dictionary<string, string>(),
        Logger = NullLogger.Instance
    };

    private static string JsonPath(string path) => path.Replace("\\", "\\\\");

    [Fact]
    public async Task Folder_ensure_creates_all_folders_and_is_idempotent()
    {
        using var dir = new TempDir();
        var a = Path.Combine(dir.Path, "Customers", "Acme", "Data");
        var b = Path.Combine(dir.Path, "Customers", "Acme", "Tally");
        var step = Step("f", ProvisioningStepKinds.FolderEnsure, parameters: $$"""{"paths":["{{JsonPath(a)}}","{{JsonPath(b)}}"]}""");

        var first = await new FolderEnsureStep().ExecuteAsync(Context(step, dir.Path), CancellationToken.None);
        var second = await new FolderEnsureStep().ExecuteAsync(Context(step, dir.Path), CancellationToken.None);

        Assert.True(first.Succeeded, first.Message);
        Assert.True(second.Succeeded, second.Message);
        Assert.True(Directory.Exists(a));
        Assert.True(Directory.Exists(b));
    }

    [Fact]
    public async Task Acl_grant_adds_one_rule_even_when_run_twice()
    {
        using var dir = new TempDir();
        var folder = Path.Combine(dir.Path, "Acme");
        Directory.CreateDirectory(folder);
        // BUILTIN\Users by SID: works on every Windows language
        var step = Step("acl", ProvisioningStepKinds.AclGrant,
            parameters: $$"""{"path":"{{JsonPath(folder)}}","identity":"sid:S-1-5-32-545","rights":"readExecute"}""");

        var first = await new AclGrantStep().ExecuteAsync(Context(step, dir.Path), CancellationToken.None);
        var second = await new AclGrantStep().ExecuteAsync(Context(step, dir.Path), CancellationToken.None);
        Assert.True(first.Succeeded, first.Message);
        Assert.True(second.Succeeded, second.Message);

        var users = new SecurityIdentifier("S-1-5-32-545");
        var rules = new DirectoryInfo(folder).GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Where(r => r.IdentityReference.Equals(users) && r.AccessControlType == AccessControlType.Allow)
            .ToList();
        Assert.Single(rules);
        Assert.True(rules[0].FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute));
        Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, rules[0].InheritanceFlags);
    }

    [Fact]
    public void Acl_rights_and_identities_parse()
    {
        // same as icacls (M) / (F): Windows always pairs these with Synchronize
        Assert.True(NativeAcl.ParseRights("modify")!.Value.HasFlag(FileSystemRights.Modify));
        Assert.True(NativeAcl.ParseRights("fullControl")!.Value.HasFlag(FileSystemRights.FullControl));
        Assert.Null(NativeAcl.ParseRights("everything"));
        Assert.Equal("S-1-5-32-555", NativeAcl.ResolveIdentity("sid:S-1-5-32-555")!.Value);
    }

    [Fact]
    public async Task Disk_check_passes_with_room_and_fails_without_retry_when_full()
    {
        using var dir = new TempDir();
        var drive = Path.GetPathRoot(dir.Path)![..1];
        var ok = await new DiskCheckStep().ExecuteAsync(
            Context(Step("d", ProvisioningStepKinds.DiskCheck, parameters: $$"""{"drive":"{{drive}}","minFreeMb":1}"""), dir.Path), CancellationToken.None);
        var full = await new DiskCheckStep().ExecuteAsync(
            Context(Step("d", ProvisioningStepKinds.DiskCheck, parameters: $$"""{"drive":"{{drive}}:","minFreeMb":999999999999}"""), dir.Path), CancellationToken.None);

        Assert.True(ok.Succeeded, ok.Message);
        Assert.False(full.Succeeded);
        Assert.False(full.Retryable);
        Assert.Equal(ProvisioningReasonCodes.DiskLow, full.ReasonCode);
    }

    [Fact]
    public async Task Installer_cache_copies_once_verifies_hash_and_returns_the_path()
    {
        using var dir = new TempDir();
        var source = Path.Combine(dir.Path, "setup.exe");
        await File.WriteAllBytesAsync(source, RandomNumberGenerator.GetBytes(300_000));
        var sha = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(source)));
        var step = Step("cache", ProvisioningStepKinds.InstallerCache, parameters: $$"""{"source":"{{JsonPath(source)}}","sha256":"{{sha.ToUpperInvariant()}}"}""");

        var first = await new InstallerCacheStep().ExecuteAsync(Context(step, dir.Path), CancellationToken.None);
        Assert.True(first.Succeeded, first.Message);
        Assert.True(File.Exists(first.ResultValue));
        Assert.StartsWith(Path.Combine(dir.Path, "installer-cache", sha), first.ResultValue);

        File.Delete(source); // a second job must not need the share any more
        var second = await new InstallerCacheStep().ExecuteAsync(Context(step, dir.Path), CancellationToken.None);
        Assert.True(second.Succeeded, second.Message);
        Assert.Contains("already cached", second.Message);
    }

    [Fact]
    public async Task Installer_cache_never_keeps_a_file_with_the_wrong_hash()
    {
        using var dir = new TempDir();
        var source = Path.Combine(dir.Path, "setup.exe");
        await File.WriteAllTextAsync(source, "tampered");
        var wrong = new string('a', 64);
        var step = Step("cache", ProvisioningStepKinds.InstallerCache, parameters: $$"""{"source":"{{JsonPath(source)}}","sha256":"{{wrong}}"}""");

        var result = await new InstallerCacheStep().ExecuteAsync(Context(step, dir.Path), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(ProvisioningReasonCodes.HashMismatch, result.ReasonCode);
        Assert.Empty(Directory.GetFiles(Path.Combine(dir.Path, "installer-cache", wrong)));
    }

    [Fact]
    public void Step_results_are_substituted_with_quotes_escaped()
    {
        var script = "& '{{step:cache}}' /S; Write-Output '{{step:other}}'";
        var result = PowerShellStep.SubstituteStepResults(script, new Dictionary<string, string>
        {
            ["cache"] = @"C:\cache\it's.exe"
        });

        Assert.Equal(@"& 'C:\cache\it''s.exe' /S; Write-Output '{{step:other}}'", result);
        Assert.Equal("no placeholders", PowerShellStep.SubstituteStepResults("no placeholders", new Dictionary<string, string> { ["a"] = "b" }));
    }
}

public sealed class AccountStepTests
{
    private sealed class FakeAccounts : ILocalAccounts
    {
        public HashSet<string> Users { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Groups { get; } = new(StringComparer.OrdinalIgnoreCase) { "Remote Desktop Users" };
        public List<(string Group, string User)> Memberships { get; } = [];
        public List<string> Calls { get; } = [];
        public AccountResult CreateResult { get; set; } = AccountResult.Success;

        public bool UserExists(string username) => Users.Contains(username);

        public List<(bool NeverExpires, bool CannotChange)> CreateFlags { get; } = [];

        public AccountResult CreateUser(string username, string? password, string? fullName, string? description, bool passwordNeverExpires, bool userCannotChangePassword)
        {
            Calls.Add("create:" + username);
            CreateFlags.Add((passwordNeverExpires, userCannotChangePassword));
            if (CreateResult.Ok)
            {
                Users.Add(username);
            }

            return CreateResult;
        }

        public AccountResult SetPassword(string username, string password)
        {
            Calls.Add("password:" + username);
            return AccountResult.Success;
        }

        public AccountResult SetFlags(string username, bool? enable, bool? passwordNeverExpires, bool? userCannotChangePassword)
        {
            Calls.Add($"flags:{username}:{enable}:{passwordNeverExpires}");
            return AccountResult.Success;
        }

        public AccountResult SetFullName(string username, string fullName)
        {
            Calls.Add("fullname:" + username);
            return AccountResult.Success;
        }

        public bool GroupExists(string group) => Groups.Contains(group);

        public AccountResult CreateGroup(string group, string? description)
        {
            Calls.Add("group:" + group);
            Groups.Add(group);
            return AccountResult.Success;
        }

        public string? ResolveGroupName(string groupOrSid) =>
            groupOrSid == "sid:S-1-5-32-555" ? "Remote Desktop Users" : Groups.Contains(groupOrSid) ? groupOrSid : null;

        public AccountResult AddUserToGroup(string group, string username)
        {
            if (!Memberships.Contains((group, username)))
            {
                Memberships.Add((group, username));
            }

            return AccountResult.Success;
        }
    }

    private static StepContext Context(ProvisioningStepSpec step, int attempt = 1) => new()
    {
        JobId = "job-1",
        Step = step,
        Attempt = attempt,
        WorkDirectory = Path.GetTempPath(),
        StepResults = new Dictionary<string, string>(),
        Logger = NullLogger.Instance
    };

    [Fact]
    public async Task New_user_is_created_with_flags()
    {
        var accounts = new FakeAccounts();
        var step = Step("u", ProvisioningStepKinds.UserEnsure, parameters: """{"username":"acme.rahul","password":"Xy!12345","fullName":"Rahul"}""");

        var result = await new UserEnsureStep(accounts).ExecuteAsync(Context(step), CancellationToken.None);

        Assert.True(result.Succeeded, result.Message);
        // enabled on create; password options left to the create call (expires per policy, like New-LocalUser today)
        Assert.Equal(["create:acme.rahul", "flags:acme.rahul:True:"], accounts.Calls);
    }

    [Fact]
    public async Task Existing_user_gets_the_new_password_like_today()
    {
        var accounts = new FakeAccounts();
        accounts.Users.Add("acme.rahul");
        var step = Step("u", ProvisioningStepKinds.UserEnsure, parameters: """{"username":"acme.rahul","password":"Xy!12345"}""");

        var result = await new UserEnsureStep(accounts).ExecuteAsync(Context(step), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Contains("password:acme.rahul", accounts.Calls);
        Assert.DoesNotContain("create:acme.rahul", accounts.Calls);
    }

    [Fact]
    public async Task Fail_if_exists_only_applies_to_the_first_attempt()
    {
        var accounts = new FakeAccounts();
        accounts.Users.Add("acme.rahul");
        var step = Step("u", ProvisioningStepKinds.UserEnsure, parameters: """{"username":"acme.rahul","password":"x","failIfExists":true}""");

        var first = await new UserEnsureStep(accounts).ExecuteAsync(Context(step, attempt: 1), CancellationToken.None);
        var retry = await new UserEnsureStep(accounts).ExecuteAsync(Context(step, attempt: 2), CancellationToken.None);

        Assert.False(first.Succeeded);
        Assert.False(first.Retryable);
        Assert.True(retry.Succeeded); // on a retry the account is the one this step created
    }

    [Fact]
    public async Task New_user_defaults_match_todays_scripts_and_existing_user_options_are_kept()
    {
        var accounts = new FakeAccounts();
        var create = Step("u", ProvisioningStepKinds.UserEnsure, parameters: """{"username":"acme.new","password":"Xy!12345"}""");
        Assert.True((await new UserEnsureStep(accounts).ExecuteAsync(Context(create), CancellationToken.None)).Succeeded);
        Assert.Equal((false, false), accounts.CreateFlags.Single()); // New-LocalUser -PasswordNeverExpires:$false

        accounts.Calls.Clear();
        accounts.Users.Add("acme.suspended");
        var existing = Step("u", ProvisioningStepKinds.UserEnsure, parameters: """{"username":"acme.suspended","password":"Xy!12345"}""");
        Assert.True((await new UserEnsureStep(accounts).ExecuteAsync(Context(existing), CancellationToken.None)).Succeeded);
        Assert.Contains("flags:acme.suspended::", accounts.Calls); // nothing forced: a disabled user stays disabled
    }

    [Fact]
    public async Task User_is_never_created_without_a_password()
    {
        var accounts = new FakeAccounts();
        var step = Step("u", ProvisioningStepKinds.UserEnsure, parameters: """{"username":"acme.nopw"}""");

        var result = await new UserEnsureStep(accounts).ExecuteAsync(Context(step), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.False(result.Retryable);
        Assert.DoesNotContain("create:acme.nopw", accounts.Calls);
    }

    [Fact]
    public async Task Password_policy_error_is_not_retried()
    {
        var accounts = new FakeAccounts { CreateResult = new AccountResult(false, "The password does not meet the password policy requirements.", 2245) };
        var step = Step("u", ProvisioningStepKinds.UserEnsure, parameters: """{"username":"acme.rahul","password":"1"}""");

        var result = await new UserEnsureStep(accounts).ExecuteAsync(Context(step), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.False(result.Retryable);
        Assert.Contains("password policy", result.Message);
    }

    [Fact]
    public async Task Group_is_created_once()
    {
        var accounts = new FakeAccounts();
        var step = Step("g", ProvisioningStepKinds.GroupEnsure, parameters: """{"name":"CC_Acme"}""");

        await new GroupEnsureStep(accounts).ExecuteAsync(Context(step), CancellationToken.None);
        var again = await new GroupEnsureStep(accounts).ExecuteAsync(Context(step), CancellationToken.None);

        Assert.True(again.Succeeded);
        Assert.Single(accounts.Calls, c => c == "group:CC_Acme");
    }

    [Fact]
    public async Task User_goes_into_the_same_groups_as_today()
    {
        var accounts = new FakeAccounts();
        accounts.Groups.Add("CC_Acme");
        var step = Step("m", ProvisioningStepKinds.GroupAddMember,
            parameters: """{"username":"acme.rahul","groups":["sid:S-1-5-32-555","CC_Acme"]}""");

        var result = await new GroupAddMemberStep(accounts).ExecuteAsync(Context(step), CancellationToken.None);
        await new GroupAddMemberStep(accounts).ExecuteAsync(Context(step), CancellationToken.None);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal([("Remote Desktop Users", "acme.rahul"), ("CC_Acme", "acme.rahul")], accounts.Memberships);
    }

    [Fact]
    public async Task Missing_group_fails_the_step()
    {
        var accounts = new FakeAccounts();
        var step = Step("m", ProvisioningStepKinds.GroupAddMember, parameters: """{"username":"acme.rahul","groups":["CC_Missing"]}""");

        var result = await new GroupAddMemberStep(accounts).ExecuteAsync(Context(step), CancellationToken.None);

        Assert.False(result.Succeeded);
    }

    [Fact]
    public void Real_netapi_reads_work_without_changing_anything()
    {
        // read-only checks on this machine: never creates users or groups here
        var accounts = new NetApiLocalAccounts();
        Assert.False(accounts.UserExists("cloudorc-test-" + Guid.NewGuid().ToString("N")[..8]));
        Assert.NotNull(accounts.ResolveGroupName("sid:S-1-5-32-555"));
        Assert.True(accounts.GroupExists(accounts.ResolveGroupName("sid:S-1-5-32-545")!));
    }
}
