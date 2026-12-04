using FmcgDms.Api.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class B01OwnerWarehouseAdmissionTests
{
    private const string Nonce = "1234567890abcdef1234567890abcdef";

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [InlineData("IntegrationTest")]
    public void Default_ordinary_profile_has_no_warehouse_qualification(string environment)
    {
        Assert.False(B01OwnerWarehouseAdmission.Enabled(Config([]), new TestEnvironment { EnvironmentName = environment }));
    }

    [Theory]
    [InlineData("Production", "1234567890abcdef1234567890abcdef")]
    [InlineData("Development", "1234567890abcdef1234567890abcdef")]
    [InlineData("IntegrationTest", "not-a-nonce")]
    [InlineData("IntegrationTest", "")]
    [InlineData("IntegrationTest", "1234567890abcdef1234567890abcdef")]
    public void Nonce_alone_or_non_test_environment_cannot_enable_qualification(string environment, string nonce)
    {
        var config = Config(new Dictionary<string, string?> { [B01OwnerWarehouseAdmission.Key] = nonce });
        Assert.Throws<InvalidOperationException>(() => B01OwnerWarehouseAdmission.Enabled(config,
            new TestEnvironment { EnvironmentName = environment }));
    }

    [Theory]
    [InlineData("App03:B01BVerifier")]
    [InlineData("App03:B01DVerifier")]
    public void Qualification_does_not_accept_isolated_verifier_flags(string flag)
    {
        var config = Config(new Dictionary<string, string?>
        {
            [B01OwnerWarehouseAdmission.Key] = Nonce, [flag] = "true"
        });
        Assert.Throws<InvalidOperationException>(() => B01OwnerWarehouseAdmission.Enabled(config,
            new TestEnvironment { EnvironmentName = "IntegrationTest" }));
    }

    private static IConfiguration Config(IEnumerable<KeyValuePair<string, string?>> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "IntegrationTest";
        public string ApplicationName { get; set; } = "B01OwnerWarehouseAdmissionTests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
