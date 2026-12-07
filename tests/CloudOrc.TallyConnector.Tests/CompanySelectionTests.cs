using System.Text.Json;
using CloudOrc.TallyConnector.Api;
using Xunit;

namespace CloudOrc.TallyConnector.Tests;

/// <summary>Which Tally companies are read: the list the server sends (several allowed), else the single company, else all.</summary>
public sealed class CompanySelectionTests
{
    [Fact]
    public void Several_chosen_companies_are_read_and_the_others_are_not()
    {
        var config = new ServerConfig { CompanyGuids = ["g-a", "G-C"] };

        Assert.True(config.WatchesCompany("g-a"));
        Assert.True(config.WatchesCompany("g-c"));
        Assert.False(config.WatchesCompany("g-b"));
    }

    [Fact]
    public void The_list_wins_over_the_single_company()
    {
        var config = new ServerConfig { CompanyGuid = "g-b", CompanyGuids = ["g-a"] };

        Assert.True(config.WatchesCompany("g-a"));
        Assert.False(config.WatchesCompany("g-b"));
    }

    [Fact]
    public void Older_servers_without_a_list_keep_the_single_company_or_all()
    {
        Assert.True(new ServerConfig { CompanyGuid = "g-a" }.WatchesCompany("g-a"));
        Assert.False(new ServerConfig { CompanyGuid = "g-a" }.WatchesCompany("g-b"));
        Assert.True(new ServerConfig().WatchesCompany("anything"));
        Assert.True(new ServerConfig { CompanyGuids = [] }.WatchesCompany("anything"));
        Assert.True(new ServerConfig { CompanyGuids = [" "] }.WatchesCompany("anything"));
    }

    [Fact]
    public void The_heartbeat_answer_is_read_from_camel_case_json()
    {
        var json = """{"events":[],"companyGuid":null,"companyGuids":["g-a","g-c"],"pollSeconds":60}""";

        var config = JsonSerializer.Deserialize<ServerConfig>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.Equal(["g-a", "g-c"], config.CompanyGuids);
        Assert.False(config.WatchesCompany("g-b"));
    }
}
