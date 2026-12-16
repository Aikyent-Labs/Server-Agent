using CloudOrc.Agent.Contracts.Provisioning;
using CloudOrc.ControlAgent.Provisioning;
using Microsoft.Extensions.Logging.Abstractions;
using static CloudOrc.ControlAgent.Tests.Provisioning.ProvisioningTestKit;

namespace CloudOrc.ControlAgent.Tests.Provisioning;

public sealed class ProvisioningStoreTests
{
    private static ProvisioningJobRow Row(string id, string state = ProvisioningJobStates.Queued) => new()
    {
        JobId = id,
        Kind = ProvisioningJobKinds.Customer,
        SlotClass = ProvisioningSlotClasses.Normal,
        State = state,
        SpecHash = "h",
        CreatedAt = DateTimeOffset.UtcNow,
        HasSpec = true
    };

    private static ProvisioningStepRow StepRow(string id, string key) => new()
    {
        JobId = id,
        StepKey = key,
        Kind = ProvisioningStepKinds.FolderEnsure,
        State = ProvisioningStepStates.Pending,
        MaxAttempts = 3
    };

    [Fact]
    public void Job_steps_and_spec_round_trip_and_spec_is_stored_protected()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "provisioning.db");
        using (var store = new ProvisioningStore(path, new PlainSpecProtector(), NullLogger<ProvisioningStore>.Instance))
        {
            store.InsertJob(Row("j1"), "{\"secret\":\"pw\"}", [StepRow("j1", "a"), StepRow("j1", "b")]);
            Assert.False(store.InMemory);
        }

        using var reopened = new ProvisioningStore(path, new PlainSpecProtector(), NullLogger<ProvisioningStore>.Instance);
        Assert.Equal(ProvisioningJobStates.Queued, reopened.GetJob("j1")!.State);
        Assert.Equal(["a", "b"], reopened.GetSteps("j1").Select(s => s.StepKey));
        Assert.Equal("{\"secret\":\"pw\"}", reopened.ReadSpec("j1"));
        Assert.Single(reopened.ListActiveJobs());

        reopened.ScrubSpec("j1");
        Assert.Null(reopened.ReadSpec("j1"));
        Assert.False(reopened.GetJob("j1")!.HasSpec);
    }

    [Fact]
    public void Dpapi_protector_round_trips_and_does_not_store_plain_text()
    {
        var protector = new DpapiSpecProtector();
        var stored = protector.Protect("{\"password\":\"P@ss\"}");
        Assert.DoesNotContain("P@ss", stored);
        Assert.Equal("{\"password\":\"P@ss\"}", protector.Unprotect(stored));
    }

    [Fact]
    public void Sequence_keeps_growing_when_a_job_is_sent_again()
    {
        using var dir = new TempDir();
        using var store = new ProvisioningStore(Path.Combine(dir.Path, "p.db"), new PlainSpecProtector(), NullLogger<ProvisioningStore>.Instance);
        store.InsertJob(Row("j1"), "{}", [StepRow("j1", "a")]);
        Assert.Equal(1, store.NextSequence("j1"));
        Assert.Equal(2, store.NextSequence("j1"));

        store.InsertJob(Row("j1"), "{}", [StepRow("j1", "a")]);
        Assert.Equal(3, store.NextSequence("j1")); // the backend dedupes by sequence: never reuse one
    }

    [Fact]
    public void Prune_deletes_old_finished_jobs_and_wipes_old_failed_specs()
    {
        using var dir = new TempDir();
        using var store = new ProvisioningStore(Path.Combine(dir.Path, "p.db"), new PlainSpecProtector(), NullLogger<ProvisioningStore>.Instance);
        var old = Row("old", ProvisioningJobStates.Succeeded);
        store.InsertJob(old, "{}", [StepRow("old", "a")]);
        old.EndedAt = DateTimeOffset.UtcNow.AddDays(-30);
        store.UpdateJob(old);

        var failed = Row("failed", ProvisioningJobStates.Failed);
        store.InsertJob(failed, "{\"pw\":1}", [StepRow("failed", "a")]);
        failed.EndedAt = DateTimeOffset.UtcNow.AddDays(-2);
        store.UpdateJob(failed);

        store.InsertJob(Row("active"), "{}", [StepRow("active", "a")]);

        store.Prune(DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow.AddHours(-24));

        Assert.Null(store.GetJob("old"));
        Assert.Null(store.ReadSpec("failed"));
        Assert.NotNull(store.GetJob("failed"));
        Assert.NotNull(store.ReadSpec("active"));
    }

    [Fact]
    public void Corrupt_database_is_moved_aside_and_a_fresh_one_is_used()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "p.db");
        File.WriteAllText(path, "this is not a sqlite database at all, just garbage bytes................................");
        using var store = new ProvisioningStore(path, new PlainSpecProtector(), NullLogger<ProvisioningStore>.Instance);
        store.InsertJob(Row("j1"), "{}", [StepRow("j1", "a")]);
        Assert.NotNull(store.GetJob("j1"));
    }
}

public sealed class ProvisioningSpecValidatorTests
{
    private static SpecValidation Validate(ProvisioningJobSpec spec, bool scripts = true) =>
        ProvisioningSpecValidator.Validate(spec, scripts, 512_000);

    private static ProvisioningStepSpec Folder(string key, string path = @"E:\Customers\Acme", string[]? deps = null) =>
        Step(key, ProvisioningStepKinds.FolderEnsure, dependsOn: deps, parameters: $$"""{"paths":["{{path.Replace("\\", "\\\\")}}"]}""");

    [Fact]
    public void A_normal_customer_job_is_valid()
    {
        var spec = Job("job-1",
            Step("disk", ProvisioningStepKinds.DiskCheck, parameters: """{"drive":"E","minFreeMb":500}"""),
            Folder("folders", deps: ["disk"]),
            Step("group", ProvisioningStepKinds.GroupEnsure, parameters: """{"name":"CC_Acme"}"""),
            Step("user", ProvisioningStepKinds.UserEnsure, parameters: """{"username":"acme.rahul","password":"Xy!12345"}"""),
            Step("members", ProvisioningStepKinds.GroupAddMember, dependsOn: ["user", "group"],
                parameters: """{"username":"acme.rahul","groups":["sid:S-1-5-32-555","CC_Acme"]}"""),
            Step("acl", ProvisioningStepKinds.AclGrant, dependsOn: ["folders", "group"],
                parameters: """{"path":"E:\\Customers\\Acme","identity":"CC_Acme","rights":"modify"}"""),
            Step("tally", ProvisioningStepKinds.PowerShell, dependsOn: ["acl"], slot: ProvisioningSlotClasses.Heavy,
                locks: [ProvisioningLocks.Installer], parameters: """{"script":"Write-Output 'ok'"}"""));

        var result = Validate(spec);
        Assert.True(result.Ok, result.Message);
    }

    [Fact]
    public void Null_or_empty_jobs_are_refused()
    {
        Assert.False(ProvisioningSpecValidator.Validate(null, true, 1000).Ok);
        Assert.False(Validate(Job("job-1")).Ok);
    }

    [Fact]
    public void Duplicate_keys_unknown_dependencies_and_cycles_are_refused()
    {
        Assert.False(Validate(Job("job-1", Folder("a"), Folder("a"))).Ok);
        Assert.False(Validate(Job("job-1", Folder("a", deps: ["missing"]))).Ok);
        Assert.False(Validate(Job("job-1", Folder("a", deps: ["b"]), Folder("b", deps: ["a"]))).Ok);
    }

    [Fact]
    public void Unknown_step_kind_and_bad_limits_are_refused()
    {
        Assert.False(Validate(Job("job-1", Step("a", "registry.write"))).Ok);
        Assert.False(Validate(Job("job-1", Step("a", ProvisioningStepKinds.PowerShell, maxAttempts: 9, parameters: """{"script":"x"}"""))).Ok);
        Assert.False(Validate(Job("job-1", Step("a", ProvisioningStepKinds.PowerShell, timeoutSeconds: 1, parameters: """{"script":"x"}"""))).Ok);
    }

    [Fact]
    public void Script_steps_are_refused_when_powershell_is_off()
    {
        var result = Validate(Job("job-1", Step("a", ProvisioningStepKinds.PowerShell, parameters: """{"script":"x"}""")), scripts: false);
        Assert.False(result.Ok);
        Assert.Equal(ProvisioningReasonCodes.ScriptStepsDisabled, result.ReasonCode);
    }

    [Theory]
    [InlineData(@"\\\\server\\share\\x")]
    [InlineData(@"E:\\Customers\\..\\Windows")]
    [InlineData("relative\\\\path")]
    public void Unsafe_folder_paths_are_refused(string jsonPath)
    {
        var step = Step("a", ProvisioningStepKinds.FolderEnsure, parameters: $$"""{"paths":["{{jsonPath}}"]}""");
        Assert.False(Validate(Job("job-1", step)).Ok);
    }

    [Theory]
    [InlineData("acme rahul")]
    [InlineData("a/b")]
    [InlineData("averyveryverylongusername")]
    [InlineData("")]
    public void Invalid_windows_user_names_are_refused(string name)
    {
        var step = Step("u", ProvisioningStepKinds.UserEnsure, parameters: $$"""{"username":"{{name}}","password":"x"}""");
        Assert.False(Validate(Job("job-1", step)).Ok);
    }

    [Fact]
    public void Installer_cache_needs_a_sha256()
    {
        var step = Step("c", ProvisioningStepKinds.InstallerCache, parameters: """{"source":"C:\\MasterApps\\tally.exe"}""");
        Assert.False(Validate(Job("job-1", step)).Ok);
    }
}
