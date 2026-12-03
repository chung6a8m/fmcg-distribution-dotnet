using FmcgDms.Api.Persistence;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class B01VerifierAdmissionTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("false", "false")]
    [InlineData("false", null)]
    public void Ordinary_host_without_verifier_authority_is_allowed(string? b, string? d)
    {
        B01VerifierAdmission.RequireOrdinaryHost(Configuration(b, d));
    }

    [Theory]
    [InlineData("true", null)]
    [InlineData(null, "true")]
    [InlineData("true", "true")]
    [InlineData("false", "true")]
    public void Ordinary_host_refuses_any_verifier_authority(string? b, string? d)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            B01VerifierAdmission.RequireOrdinaryHost(Configuration(b, d)));
        Assert.Contains("B01 verifier flags are prohibited", error.Message);
    }

    [Theory]
    [InlineData("invalid", null)]
    [InlineData(null, "invalid")]
    public void Malformed_verifier_authority_fails_closed(string? b, string? d)
    {
        Assert.Throws<InvalidOperationException>(() =>
            B01VerifierAdmission.RequireOrdinaryHost(Configuration(b, d)));
    }

    private static IConfiguration Configuration(string? b, string? d) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App03:B01BVerifier"] = b,
            ["App03:B01DVerifier"] = d
        }).Build();
}
