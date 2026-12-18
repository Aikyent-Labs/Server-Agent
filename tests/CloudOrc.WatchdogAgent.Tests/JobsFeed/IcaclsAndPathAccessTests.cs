using System.Text.Json;
using CloudOrc.WatchdogAgent.JobsFeed.Diagnostics;

namespace CloudOrc.WatchdogAgent.Tests.JobsFeed;

public sealed class IcaclsAndPathAccessTests : IDisposable
{
    private const string SampleOutput = """
        D:\Tally Data\acme NT AUTHORITY\SYSTEM:(OI)(CI)(F)
                                BUILTIN\Administrators:(OI)(CI)(F)
                                WIN-SRV1\CC_acme:(OI)(CI)(M)
                                WIN-SRV1\acme_user1:(OI)(CI)(RX)
                                WIN-SRV1\bob:(DENY)(W,D)
                                BUILTIN\Users:(I)(OI)(CI)(R)
                                CREATOR OWNER:(OI)(CI)(IO)(F)

        Successfully processed 1 files; Failed processing 0 files
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cloudorc-wd-icacls", Guid.NewGuid().ToString("N"));

    public IcaclsAndPathAccessTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Parses_allow_deny_inherited_and_skips_the_summary_line()
    {
        var entries = IcaclsParser.Parse(SampleOutput, @"D:\Tally Data\acme");

        Assert.Equal(7, entries.Count);
        Assert.Equal(@"NT AUTHORITY\SYSTEM", entries[0].Principal);
        Assert.Equal("full", entries[0].Level);
        Assert.Equal("modify", entries.Single(e => e.Principal.EndsWith("CC_acme")).Level);
        Assert.Equal("readExecute", entries.Single(e => e.Principal.EndsWith("acme_user1")).Level);

        var bob = entries.Single(e => e.Principal.EndsWith("bob"));
        Assert.True(bob.Deny);
        Assert.Equal(["W", "D"], bob.Rights);

        var users = entries.Single(e => e.Principal == @"BUILTIN\Users");
        Assert.True(users.Inherited);
        Assert.Equal("read", users.Level);
        Assert.Contains("IO", entries.Single(e => e.Principal == "CREATOR OWNER").Flags);
    }

    [Theory]
    [InlineData(@"WIN-SRV1\CC_acme", "CC_acme", true)]
    [InlineData(@"WIN-SRV1\CC_acme", "cc_ACME", true)]
    [InlineData(@"WIN-SRV1\CC_acme", @"WIN-SRV1\CC_acme", true)]
    [InlineData(@"WIN-SRV1\CC_acme", @"OTHER\CC_acme", false)]
    [InlineData(@"WIN-SRV1\CC_acme2", "CC_acme", false)]
    [InlineData("CREATOR OWNER", "CREATOR OWNER", true)]
    public void Principal_matching(string entry, string wanted, bool expected) =>
        Assert.Equal(expected, IcaclsParser.Matches(entry, wanted));

    [Fact]
    public async Task Path_access_ok_when_every_principal_has_read_execute_or_more()
    {
        var check = new PathAccessCheck((_, _) => Task.FromResult((0, SampleOutput.Replace(@"D:\Tally Data\acme", _dir))));
        var result = await check.RunAsync(Params(new { path = _dir, principals = new[] { "CC_acme", "acme_user1" } }), CancellationToken.None);

        Assert.True(result.Ok, result.Detail);
        Assert.Equal(true, result.Evidence["exists"]);
        Assert.Contains("DENY", result.Detail); // bob's deny on the path is still mentioned
    }

    [Fact]
    public async Task Path_access_reports_missing_allow_and_deny_entries()
    {
        var check = new PathAccessCheck((_, _) => Task.FromResult((0, SampleOutput.Replace(@"D:\Tally Data\acme", _dir))));
        var result = await check.RunAsync(Params(new { path = _dir, principals = new[] { "bob", "nobody", "Users" } }), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("bob: no allow rule", result.Detail);
        Assert.Contains("bob: DENY W,D", result.Detail);
        Assert.Contains("nobody: no allow rule with Read & Execute (best: none)", result.Detail);
        Assert.Contains("Users: no allow rule with Read & Execute (best: read)", result.Detail);
    }

    [Fact]
    public async Task Missing_path_is_not_ok_and_icacls_is_not_run()
    {
        var ran = false;
        var check = new PathAccessCheck((_, _) => { ran = true; return Task.FromResult((0, "")); });
        var result = await check.RunAsync(Params(new { path = Path.Combine(_dir, "missing"), principals = new[] { "x" } }), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(false, result.Evidence["exists"]);
        Assert.False(ran);
    }

    [Fact]
    public async Task Real_icacls_output_of_this_machine_parses()
    {
        // read-only listing of a temp folder of the current user
        var result = await new PathAccessCheck().RunAsync(Params(new { path = _dir, principals = Array.Empty<string>() }), CancellationToken.None);

        Assert.True(result.Ok, result.Detail);
        var entries = Assert.IsAssignableFrom<System.Collections.IEnumerable>(result.Evidence["entries"]);
        Assert.NotEmpty(entries.Cast<object>());
    }

    private static JsonElement Params(object value) => JsonSerializer.SerializeToElement(value);
}
