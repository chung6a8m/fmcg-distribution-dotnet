using System.Text.RegularExpressions;

namespace FmcgDms.Api.Persistence;

// Explicit qualification of the ordinary executable, never sale admission.
internal static class B01OwnerWarehouseAdmission
{
    internal const string Key = "App03:OwnerWarehouseQualificationNonce";

    internal static bool Enabled(IConfiguration config, IHostEnvironment host)
    {
        if (config[Key] is not string nonce) return false;
        B01VerifierAdmission.RequireOrdinaryHost(config);
        if (!host.IsEnvironment("IntegrationTest") ||
            !Regex.IsMatch(nonce, @"\A[a-f0-9]{32}\z") ||
            nonce != config["App02C1:Nonce"] || nonce != config["App02D4:Nonce"] ||
            config["App03:Profile"] != App03A1Profile.SuccessorName ||
            config[App03A1Profile.DayBootstrapKey] != App03A1Profile.DayBootstrapVersion ||
            config["App02D4:Profile"] != "D4-v0.1" ||
            !config.GetValue<bool>("App03:Workspace") ||
            !config.GetValue<bool>("SyntheticAuth:Enabled") ||
            !config.GetValue<bool>("App02C2:DedicatedRuntime") ||
            config.GetValue<bool>("App02Worker:Enabled") ||
            Enumerable.Range(1, 5).Any(i => !config.GetValue<bool>($"App02C{i}:Enabled")) ||
            Enumerable.Range(1, 4).Any(i => !config.GetValue<bool>($"App02D{i}:Enabled")) ||
            Enumerable.Range(1, 8).Any(i => !config.GetValue<bool>($"DevF{i:00}:Enabled")) ||
            App02c6Clock.GetConfiguredPath(config, host) is null)
            throw new InvalidOperationException("Owner B warehouse qualification requires the exact owned synthetic successor session.");
        return true;
    }
}
