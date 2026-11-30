using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class SecretProviderConfigurationValidatorTests
{
    [Fact]
    public void Provider_parameter_reference_is_rejected()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Parameters:Address"] = "https://vault.test",
            ["Parameters:Token_REF"] = "ref:another-provider:token#value"
        }).Build();

        var exception = FluentActions.Invoking(() =>
                SecretProviderConfigurationValidator.RejectReferences("primary", configuration.GetSection("Parameters")))
            .Should().Throw<InvalidOperationException>().Which;

        exception.Message.Should().Contain("Token_REF").And.Contain("cannot use _REF");
    }
}
