using AwesomeAssertions;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Tests.Integrations;

public sealed class IntegrationSettingsStoreStorageFormTests
{
    [Fact]
    public void Secret_references_are_detected_before_sensitive_value_protection()
    {
        IntegrationSettingsStore.IsSecretReference("ref:vault:home/plugin#token").Should().BeTrue();
        IntegrationSettingsStore.IsSecretReference("token-value").Should().BeFalse();
        IntegrationSettingsStore.IsSecretReference("enc:protected-value").Should().BeFalse();
        IntegrationSettingsStore.IsSecretReference(null).Should().BeFalse();
    }
}
