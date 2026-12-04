namespace FmcgDms.Api.Persistence;

internal static class B01VerifierAdmission
{
    internal static void RequireOrdinaryHost(IConfiguration configuration)
    {
        if (configuration.GetValue<bool>("App03:B01BVerifier")
            || configuration.GetValue<bool>("App03:B01DVerifier"))
            throw new InvalidOperationException("B01 verifier flags are prohibited in the ordinary API host.");
    }
}
