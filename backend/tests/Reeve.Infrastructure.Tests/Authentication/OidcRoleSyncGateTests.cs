using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class OidcRoleSyncGateTests
{
    private static readonly Guid ProviderId = Guid.NewGuid();

    [Fact]
    public void A_provider_without_idp_roles_is_ruled_out_by_the_state_read()
    {
        CreateGate(false).RulesOut(ProviderId).Should().BeTrue();
    }

    [Fact]
    public void A_provider_with_idp_roles_is_not_ruled_out()
    {
        CreateGate(true).RulesOut(ProviderId).Should().BeFalse();
    }

    [Fact]
    public void No_generation_rules_nothing_out()
    {
        var config = Substitute.For<IFeatureConfig<OidcConfig>>();
        config.TryGet().Returns((OidcConfig?)null);
        new OidcRoleSyncGate(config).RulesOut(ProviderId).Should().BeFalse();
    }

    private static OidcRoleSyncGate CreateGate(bool syncs)
    {
        var provider = new OidcProviderConfig(ProviderId, "IdP", "https://idp.example",
            "https://idp.example/metadata", "https://idp.example/auth", "https://idp.example/token", "client", null,
            "openid", "/callback", false, syncs, null, false, false);
        var config = Substitute.For<IFeatureConfig<OidcConfig>>();
        config.TryGet().Returns(new OidcConfig(true, false, [provider]));
        return new OidcRoleSyncGate(config);
    }
}
