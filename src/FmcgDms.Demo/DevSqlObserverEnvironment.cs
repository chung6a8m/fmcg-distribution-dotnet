using System.Diagnostics;

namespace FmcgDms.Demo;

// Only the admitted parent can grant its managed child the setup diagnostic
// mode. Preserve the small ordinary environment; never inherit arbitrary flags.
internal static class DevSqlObserverEnvironment
{
    internal const string BasicMode = "basic";
    internal const string ConfirmMode = "confirmStatementPlan";
    private const string ConfirmChild = "FMCG_DEV_SQL_CONFIRM_CHILD";
    private const string ConfirmBranch = "refs/heads/diag/f232-09-d2-command-witness";
    private static readonly string[] RuntimeVariables =
        ["SystemRoot", "LOCALAPPDATA", "USERPROFILE", "TEMP", "TMP", "DOTNET_ROOT"];
    private static readonly string[] ConfirmFlags =
        ["FMCG_D2_PEER_WITNESS", "FMCG_D2_LOAD_SETUP_WITNESS", "FMCG_F23209_WITNESS",
            "FMCG_F23209C_WITNESS", "FMCG_F23209C_SETUP_ONLY"];

    internal static void Configure(ProcessStartInfo start, Func<string, string?> parent,
        bool isWindows, string profile, string scope)
    {
        bool confirm = IsConfirmLane(parent, isWindows, profile, scope);
        start.Environment.Clear();
        foreach (string name in RuntimeVariables)
            if (parent(name) is string value) start.Environment[name] = value;
        // These are the existing ordinary observer child markers. Its guarded
        // entry, private pipe, owned database checks and cleanup remain intact.
        start.Environment["GITHUB_ACTIONS"] = "true";
        start.Environment["RUNNER_OS"] = "Windows";
        start.Environment["FMCG_DEV_SQL_CHILD"] = "1";
        if (!confirm) return;

        foreach (string name in ConfirmFlags) start.Environment[name] = "1";
        start.Environment["GITHUB_EVENT_NAME"] = "push";
        start.Environment["GITHUB_REF"] = ConfirmBranch;
        start.Environment[ConfirmChild] = "1";
    }

    internal static string ObservationMode(Func<string, string?> child,
        bool isWindows, string profile, string scope) =>
        child("FMCG_DEV_SQL_CHILD") == "1" && child(ConfirmChild) == "1"
        && IsConfirmLane(child, isWindows, profile, scope) ? ConfirmMode : BasicMode;

    private static bool IsConfirmLane(Func<string, string?> environment,
        bool isWindows, string profile, string scope) =>
        isWindows && profile == "app02d2" && scope == "setup"
        && environment("GITHUB_ACTIONS") == "true" && environment("RUNNER_OS") == "Windows"
        && environment("GITHUB_EVENT_NAME") == "push" && environment("GITHUB_REF") == ConfirmBranch
        && ConfirmFlags.All(name => environment(name) == "1");
}
