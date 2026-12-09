using CloudOrc.Agent.Contracts.DriveGuard;
using CloudOrc.ControlAgent.DriveGuard;

namespace CloudOrc.ControlAgent.Tests.DriveGuard;

public class DriveGuardEngineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private sealed class FakePlatform : IDriveGuardPlatform
    {
        public List<char> Volumes { get; } = ['C', 'E', 'F', 'G'];
        public Dictionary<char, string> Subst { get; } = new();
        public Dictionary<string, string> Sids { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Denies { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Existing { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool?> TallyData { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Writes { get; } = [];
        public List<char> RemovedSubst { get; } = [];

        public IReadOnlyList<char> RealVolumes() => Volumes;
        public IReadOnlyDictionary<char, string> MachineSubst() => Subst;
        public string? ResolveSid(string username) => Sids.TryGetValue(username, out var s) ? s : null;
        public bool HasDeny(string path, string sid) => Denies.Contains(Key(path, sid));

        public void AddDeny(string path, string sid)
        {
            Denies.Add(Key(path, sid));
            Writes.Add("deny " + Key(path, sid));
        }

        public void RemoveDeny(string path, string sid)
        {
            Denies.Remove(Key(path, sid));
            Writes.Add("remove " + Key(path, sid));
        }

        public bool RemoveMachineSubst(char letter)
        {
            RemovedSubst.Add(letter);
            Subst.Remove(letter);
            return true;
        }

        public bool DirectoryExists(string path) => Existing.Contains(path.TrimEnd('\\'));

        public bool? TallyDataOnVirtual(string workspaceRoot, char virtualLetter) =>
            TallyData.TryGetValue(workspaceRoot, out var v) ? v : true;

        public static string Key(string path, string sid) => path.TrimEnd('\\') + "|" + sid;
    }

    private static DriveGuardPolicy Policy(params DriveGuardUserPolicy[] users) => new()
    {
        Revision = "r1",
        Enabled = true,
        LaunchMode = DriveGuardLaunchModes.Block,
        IntervalSeconds = 90,
        Users = users,
        CustomerFolders = users.Select(u => u.WorkspaceRoot!).Where(w => w is not null).ToList()
    };

    private static DriveGuardUserPolicy VirtualUser(string name = "cust01") => new()
    {
        Username = name,
        CustomerId = "c1",
        Mode = DriveGuardModes.Virtual,
        AllowedLetter = "A",
        PhysicalLetter = "F",
        WorkspaceRoot = @"F:\2047\CUST01"
    };

    private static DriveGuardUserPolicy PhysicalUser(string name = "mig01") => new()
    {
        Username = name,
        CustomerId = "c2",
        Mode = DriveGuardModes.Physical,
        AllowedLetter = "G",
        PhysicalLetter = "G",
        WorkspaceRoot = @"G:\"
    };

    [Fact]
    public void VirtualUser_AllOtherVolumesAndOwnPhysicalAreDenied_CNever()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        var round = new DriveGuardEngine(p).Run(Policy(VirtualUser()), Now);

        var status = Assert.Single(round.Users);
        Assert.Equal(DriveGuardStates.Fixed, status.State);
        Assert.Equal(["E", "F", "G"], status.HiddenLetters);
        Assert.Equal(["A", "C"], status.AllowedLetters);
        Assert.DoesNotContain(p.Writes, w => w.Contains(@"C:|"));
    }

    [Fact]
    public void SecondRound_WithNoDrift_WritesNothing()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        var engine = new DriveGuardEngine(p);
        engine.Run(Policy(VirtualUser()), Now);
        p.Writes.Clear();

        var status = Assert.Single(engine.Run(Policy(VirtualUser()), Now).Users);

        Assert.Equal(DriveGuardStates.Ok, status.State);
        Assert.Empty(p.Writes);
    }

    [Fact]
    public void NewDiskAddedLater_IsDeniedOnNextRound()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        var engine = new DriveGuardEngine(p);
        engine.Run(Policy(VirtualUser()), Now);
        p.Volumes.Add('H');

        var status = Assert.Single(engine.Run(Policy(VirtualUser()), Now).Users);

        Assert.Contains("deny:H", status.Fixed);
    }

    [Fact]
    public void PhysicalUser_OwnDriveDenyIsRemoved_OthersDenied()
    {
        var p = new FakePlatform();
        p.Sids["mig01"] = "S-2";
        p.Denies.Add(FakePlatform.Key(@"G:\", "S-2"));

        var status = Assert.Single(new DriveGuardEngine(p).Run(Policy(PhysicalUser()), Now).Users);

        Assert.Contains("remove-deny:G", status.Fixed);
        Assert.Equal(["E", "F"], status.HiddenLetters);
        Assert.False(p.HasDeny(@"G:\", "S-2"));
    }

    [Fact]
    public void VirtualUser_TallyDataOnPhysicalPath_KeepsOwnVolumeVisible_AndWarns()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        p.TallyData[@"F:\2047\CUST01"] = false;

        var status = Assert.Single(new DriveGuardEngine(p).Run(Policy(VirtualUser()), Now).Users);

        Assert.DoesNotContain("F", status.HiddenLetters);
        Assert.Contains(status.Issues, i => i.Code == DriveGuardIssueCodes.TallyDataOnPhysical);
        Assert.False(p.HasDeny(@"F:\", "S-1"));
    }

    [Fact]
    public void StraySubst_IsReportedAndHiddenPerUser_ButNotRemovedByDefault()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        p.Subst['K'] = @"H:\old\gone-customer";
        p.Existing.Add(@"H:\old\gone-customer");

        var round = new DriveGuardEngine(p).Run(Policy(VirtualUser()), Now);

        Assert.Contains(round.ServerIssues, i => i.Code == DriveGuardIssueCodes.StraySubst && i.Letter == "K");
        Assert.Empty(p.RemovedSubst);
        Assert.True(p.HasDeny(@"H:\old\gone-customer", "S-1"));
    }

    [Fact]
    public void StraySubst_IsRemovedWhenPolicyAllows()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        p.Subst['K'] = @"H:\old\gone-customer";
        var policy = Policy(VirtualUser());
        policy = new DriveGuardPolicy
        {
            Revision = policy.Revision, Enabled = true, LaunchMode = policy.LaunchMode, IntervalSeconds = 90,
            Users = policy.Users, CustomerFolders = policy.CustomerFolders, RemoveStraySubst = true
        };

        var round = new DriveGuardEngine(p).Run(policy, Now);

        Assert.Equal(['K'], p.RemovedSubst);
        Assert.Contains(round.ServerIssues, i => i.Code == DriveGuardIssueCodes.StraySubstRemoved);
    }

    [Fact]
    public void AnotherCustomersMachineLetter_IsDeniedForOthers_NotForItsOwner()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        p.Sids["mach01"] = "S-3";
        var owner = new DriveGuardUserPolicy
        {
            Username = "mach01", Mode = DriveGuardModes.Virtual, AllowedLetter = "M", PhysicalLetter = "E", WorkspaceRoot = @"E:\org\MACH01"
        };
        p.Subst['M'] = @"E:\org\MACH01";
        p.Existing.Add(@"E:\org\MACH01");

        var round = new DriveGuardEngine(p).Run(Policy(VirtualUser(), owner), Now);

        Assert.Empty(round.ServerIssues); // belongs to a customer: not stray
        Assert.True(p.HasDeny(@"E:\org\MACH01", "S-1"));
        Assert.False(p.HasDeny(@"E:\org\MACH01", "S-3"));
    }

    [Fact]
    public void SystemFolderSubstOnC_IsNeverTouched()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        p.Subst['T'] = @"C:\Tools";
        p.Existing.Add(@"C:\Tools");

        var round = new DriveGuardEngine(p).Run(Policy(VirtualUser()), Now);

        Assert.Empty(round.ServerIssues);
        Assert.False(p.HasDeny(@"C:\Tools", "S-1"));
    }

    [Fact]
    public void NoVolumes_TouchesNothing()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        p.Volumes.Clear();

        var round = new DriveGuardEngine(p).Run(Policy(VirtualUser()), Now);

        Assert.Empty(round.Users);
        Assert.Contains(round.ServerIssues, i => i.Code == DriveGuardIssueCodes.NoVolumes);
        Assert.Empty(p.Writes);
    }

    [Fact]
    public void UnknownWindowsUser_IsAWarning_NotAFailure()
    {
        var p = new FakePlatform();

        var status = Assert.Single(new DriveGuardEngine(p).Run(Policy(VirtualUser()), Now).Users);

        Assert.Equal(DriveGuardStates.Warning, status.State);
        Assert.Empty(p.Writes);
    }

    [Fact]
    public void Launch_ExactlyAllowed_IsOk()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";

        var d = new DriveGuardEngine(p).CheckLaunch(Policy(VirtualUser()), "CUST01", ["C", "A"], final: false, Now);

        Assert.Equal(DriveGuardVerdicts.Ok, d.Response.Verdict);
    }

    [Fact]
    public void Launch_ExtraDrive_FirstFixesAndAsksRecheck_ThenFinalWrongBlocks()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        var engine = new DriveGuardEngine(p);

        var first = engine.CheckLaunch(Policy(VirtualUser()), "cust01", ["C", "A", "E"], final: false, Now);
        Assert.Equal(DriveGuardVerdicts.Recheck, first.Response.Verdict);
        Assert.Equal(["E"], first.Response.Unexpected);
        Assert.True(p.HasDeny(@"E:\", "S-1"));

        var final = engine.CheckLaunch(Policy(VirtualUser()), "cust01", ["C", "A", "E"], final: true, Now);
        Assert.Equal(DriveGuardVerdicts.Wrong, final.Response.Verdict);
        Assert.False(final.Response.Ok); // block mode
        Assert.Equal(DriveGuardStates.Failed, final.Status!.State);
    }

    [Fact]
    public void Launch_WarnMode_WrongStillLetsTallyStart()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        var policy = new DriveGuardPolicy { Revision = "r", Enabled = true, LaunchMode = DriveGuardLaunchModes.Warn, Users = [VirtualUser()] };

        var final = new DriveGuardEngine(p).CheckLaunch(policy, "cust01", ["C", "A", "E"], final: true, Now);

        Assert.Equal(DriveGuardVerdicts.Wrong, final.Response.Verdict);
        Assert.True(final.Response.Ok);
    }

    [Fact]
    public void Launch_OnlyOwnDriveMissing_NeverBlocks_ButIsReported()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";

        var final = new DriveGuardEngine(p).CheckLaunch(Policy(VirtualUser()), "cust01", ["C"], final: true, Now);

        Assert.Equal(DriveGuardVerdicts.Ok, final.Response.Verdict);
        Assert.True(final.Response.Ok);
        Assert.Equal(["A"], final.Response.Missing);
        Assert.Equal(DriveGuardStates.Warning, final.Status!.State);
    }

    [Fact]
    public void Launch_CdNetworkOrRedirectedLetter_IsIgnored_InBlockMode()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        // D: (DVD/ISO), Z: (network share) and T: (TSplus client drive) are not real volumes or machine SUBST.
        var d = new DriveGuardEngine(p).CheckLaunch(Policy(VirtualUser()), "cust01", ["C", "A", "D", "T", "Z"], final: true, Now);

        Assert.Equal(DriveGuardVerdicts.Ok, d.Response.Verdict);
        Assert.True(d.Response.Ok);
    }

    [Fact]
    public void Launch_ForeignMachineSubstLetter_CountsAsWrong()
    {
        var p = new FakePlatform();
        p.Sids["cust01"] = "S-1";
        p.Subst['K'] = @"E:\Customers\Other";

        var d = new DriveGuardEngine(p).CheckLaunch(Policy(VirtualUser()), "cust01", ["C", "A", "K"], final: true, Now);

        Assert.Equal(DriveGuardVerdicts.Wrong, d.Response.Verdict);
        Assert.Equal(["K"], d.Response.Unexpected);
    }

    [Fact]
    public void Launch_UserWithoutPolicy_IsNotManaged()
    {
        var d = new DriveGuardEngine(new FakePlatform()).CheckLaunch(Policy(VirtualUser()), "administrator", ["C", "E"], false, Now);

        Assert.Equal(DriveGuardVerdicts.NotManaged, d.Response.Verdict);
        Assert.True(d.Response.Ok);
    }

    [Fact]
    public void Launch_GuardDisabled_IsNotManaged()
    {
        var policy = new DriveGuardPolicy { Enabled = false, Users = [VirtualUser()] };

        var d = new DriveGuardEngine(new FakePlatform()).CheckLaunch(policy, "cust01", ["C", "E"], false, Now);

        Assert.Equal(DriveGuardVerdicts.NotManaged, d.Response.Verdict);
    }
}
