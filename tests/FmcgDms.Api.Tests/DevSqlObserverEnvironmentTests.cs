using System.Diagnostics;
using FmcgDms.Demo;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class DevSqlObserverEnvironmentTests
{
    private static Dictionary<string, string?> Parent() => new(StringComparer.Ordinal)
    {
        ["SystemRoot"] = @"C:\Windows",
        ["LOCALAPPDATA"] = @"C:\Users\runner\AppData\Local",
        ["USERPROFILE"] = @"C:\Users\runner",
        ["TEMP"] = @"D:\temp",
        ["TMP"] = @"D:\temp",
        ["DOTNET_ROOT"] = @"C:\dotnet",
        ["GITHUB_ACTIONS"] = "true",
        ["RUNNER_OS"] = "Windows",
        ["FMCG_D2_PEER_WITNESS"] = "1",
        ["FMCG_D2_LOAD_SETUP_WITNESS"] = "1",
        ["FMCG_F23209_WITNESS"] = "1",
        ["FMCG_F23209C_WITNESS"] = "1",
        ["FMCG_F23209C_SETUP_ONLY"] = "1",
        ["GITHUB_EVENT_NAME"] = "push",
        ["GITHUB_REF"] = "refs/heads/diag/f232-09-d2-command-witness",
        ["GITHUB_TOKEN"] = "must-not-inherit",
        ["UNRELATED_OBSERVER_FLAG"] = "must-not-inherit"
    };

    private static ProcessStartInfo Configure(Dictionary<string, string?> parent,
        bool isWindows = true, string profile = "app02d2", string scope = "setup")
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        // ProcessStartInfo starts with an inherited environment. Stale child
        // capability and unrelated values must be cleared, not silently reused.
        start.Environment["FMCG_DEV_SQL_CONFIRM_CHILD"] = "1";
        start.Environment["GITHUB_TOKEN"] = "inherited-secret";
        start.Environment["UNRELATED_OBSERVER_FLAG"] = "inherited-value";
        DevSqlObserverEnvironment.Configure(start, name => parent.GetValueOrDefault(name),
            isWindows, profile, scope);
        return start;
    }

    private static string Mode(ProcessStartInfo start, bool isWindows = true,
        string profile = "app02d2", string scope = "setup") =>
        DevSqlObserverEnvironment.ObservationMode(
            name => start.Environment.TryGetValue(name, out var value) ? value : null,
            isWindows, profile, scope);

    [Fact]
    public void Admitted_parent_environment_enables_extended_child_without_inheriting_unrelated_values()
    {
        var parent = Parent();
        var start = Configure(parent);

        Assert.Equal("confirmStatementPlan", Mode(start));
        Assert.Equal("1", start.Environment["FMCG_DEV_SQL_CHILD"]);
        Assert.Equal("1", start.Environment["FMCG_DEV_SQL_CONFIRM_CHILD"]);
        Assert.Equal(parent["SystemRoot"], start.Environment["SystemRoot"]);
        Assert.Equal(parent["DOTNET_ROOT"], start.Environment["DOTNET_ROOT"]);
        Assert.False(start.Environment.ContainsKey("GITHUB_TOKEN"));
        Assert.False(start.Environment.ContainsKey("UNRELATED_OBSERVER_FLAG"));
        Assert.Equal(new[]
        {
            "DOTNET_ROOT", "FMCG_D2_LOAD_SETUP_WITNESS", "FMCG_D2_PEER_WITNESS",
            "FMCG_DEV_SQL_CHILD", "FMCG_DEV_SQL_CONFIRM_CHILD", "FMCG_F23209C_SETUP_ONLY",
            "FMCG_F23209C_WITNESS", "FMCG_F23209_WITNESS", "GITHUB_ACTIONS", "GITHUB_EVENT_NAME",
            "GITHUB_REF", "LOCALAPPDATA", "RUNNER_OS", "SystemRoot", "TEMP", "TMP", "USERPROFILE"
        }.Order(StringComparer.Ordinal), start.Environment.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("GITHUB_ACTIONS")]
    [InlineData("RUNNER_OS")]
    [InlineData("FMCG_D2_PEER_WITNESS")]
    [InlineData("FMCG_D2_LOAD_SETUP_WITNESS")]
    [InlineData("FMCG_F23209_WITNESS")]
    [InlineData("FMCG_F23209C_WITNESS")]
    [InlineData("FMCG_F23209C_SETUP_ONLY")]
    [InlineData("GITHUB_EVENT_NAME")]
    [InlineData("GITHUB_REF")]
    public void Missing_parent_admission_value_cannot_survive_as_inherited_child_capability(string missing)
    {
        var parent = Parent();
        parent.Remove(missing);
        var start = Configure(parent);

        Assert.Equal("basic", Mode(start));
        Assert.False(start.Environment.ContainsKey("FMCG_DEV_SQL_CONFIRM_CHILD"));
        Assert.False(start.Environment.ContainsKey("FMCG_F23209C_WITNESS"));
        Assert.Equal("1", start.Environment["FMCG_DEV_SQL_CHILD"]);
    }

    [Theory]
    [InlineData("GITHUB_ACTIONS", "false")]
    [InlineData("RUNNER_OS", "Linux")]
    [InlineData("FMCG_D2_PEER_WITNESS", "0")]
    [InlineData("FMCG_D2_LOAD_SETUP_WITNESS", "0")]
    [InlineData("FMCG_F23209_WITNESS", "0")]
    [InlineData("FMCG_F23209C_WITNESS", "0")]
    [InlineData("FMCG_F23209C_SETUP_ONLY", "0")]
    [InlineData("GITHUB_EVENT_NAME", "pull_request")]
    [InlineData("GITHUB_REF", "refs/heads/main")]
    public void Invalid_parent_admission_value_keeps_child_in_basic_mode(string name, string value)
    {
        var parent = Parent();
        parent[name] = value;
        Assert.Equal("basic", Mode(Configure(parent)));
    }

    [Theory]
    [InlineData(false, "app02d2", "setup")]
    [InlineData(true, "app02d1", "setup")]
    [InlineData(true, "app02d2", "initial")]
    [InlineData(true, "app02d2", "D2-08-A")]
    [InlineData(true, "app03-6", "resume")]
    public void Parent_admission_is_bound_to_real_os_profile_and_scope(bool isWindows, string profile, string scope)
    {
        var start = Configure(Parent(), isWindows, profile, scope);
        // Even if a different caller supplies the eligible child scope later,
        // the parent did not grant the extended capability.
        Assert.Equal("basic", Mode(start));
    }

    [Theory]
    [InlineData("GITHUB_ACTIONS")]
    [InlineData("RUNNER_OS")]
    [InlineData("FMCG_DEV_SQL_CHILD")]
    [InlineData("FMCG_DEV_SQL_CONFIRM_CHILD")]
    [InlineData("FMCG_D2_PEER_WITNESS")]
    [InlineData("FMCG_D2_LOAD_SETUP_WITNESS")]
    [InlineData("FMCG_F23209_WITNESS")]
    [InlineData("FMCG_F23209C_WITNESS")]
    [InlineData("FMCG_F23209C_SETUP_ONLY")]
    [InlineData("GITHUB_EVENT_NAME")]
    [InlineData("GITHUB_REF")]
    public void Child_rechecks_every_capability_and_admission_value(string missing)
    {
        var start = Configure(Parent());
        start.Environment.Remove(missing);
        Assert.Equal("basic", Mode(start));
    }

    [Theory]
    [InlineData(false, "app02d2", "setup")]
    [InlineData(true, "app02d1", "setup")]
    [InlineData(true, "app02d2", "initial")]
    [InlineData(true, "app02d2", "D2-08-A")]
    [InlineData(true, "app03-6", "resume")]
    public void Child_rechecks_real_os_profile_and_scope(bool isWindows, string profile, string scope)
        => Assert.Equal("basic", Mode(Configure(Parent()), isWindows, profile, scope));

    [Fact]
    public void Parent_flags_alone_do_not_admit_an_unmanaged_child()
    {
        var parent = Parent();
        Assert.Equal("basic", DevSqlObserverEnvironment.ObservationMode(
            name => parent.GetValueOrDefault(name), true, "app02d2", "setup"));
    }

    [Fact]
    public void Ordinary_observer_keeps_its_existing_environment_allowlist()
    {
        var parent = Parent();
        var start = Configure(parent, profile: "app03-6", scope: "resume");

        Assert.Equal("basic", Mode(start, profile: "app03-6", scope: "resume"));
        Assert.Equal(new[]
        {
            "DOTNET_ROOT", "FMCG_DEV_SQL_CHILD", "GITHUB_ACTIONS", "LOCALAPPDATA", "RUNNER_OS",
            "SystemRoot", "TEMP", "TMP", "USERPROFILE"
        }.Order(StringComparer.Ordinal), start.Environment.Keys.Order(StringComparer.Ordinal));
    }
}
