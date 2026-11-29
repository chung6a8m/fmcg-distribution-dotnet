namespace FmcgDms.Demo;

// Pure experiment plan; shared by the launcher and linked regression tests.
internal static partial class Rel755c5Experiment
{
    internal static string? ParseArm(string? arm) => arm is "lightweight" or "delay-only" or "observer" ? arm : null;
    internal static bool IsControlledScope(string scope) => DevSqlObserverProtocol.IsEarlyD2Scope(scope) ||
        scope is "D2-12-A" or "D2-12-B" or "D2-13-A" or "D2-13-B";
    internal static int PreparationMs(string arm) => arm switch
    {
        "lightweight" => 0,
        "delay-only" or "observer" => 12000,
        _ => throw new ArgumentOutOfRangeException(nameof(arm))
    };
    internal static bool HasObservers(string arm) => arm switch
    {
        "observer" => true,
        "lightweight" or "delay-only" => false,
        _ => throw new ArgumentOutOfRangeException(nameof(arm))
    };
}
