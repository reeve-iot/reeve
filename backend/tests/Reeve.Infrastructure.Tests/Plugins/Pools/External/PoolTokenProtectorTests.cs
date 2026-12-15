using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed class PoolTokenProtectorTests
{
    [Fact]
    public void A_protected_token_reads_back_as_the_raw_token_and_does_not_hold_it_in_clear()
    {
        var protector = new PoolTokenProtector(new EphemeralDataProtectionProvider());
        var token = PoolTokens.Generate();

        var protectedToken = protector.Protect(token);

        protectedToken.Contains(token.Raw, StringComparison.Ordinal).Should().BeFalse("the stored copy is not the token in clear");
        (protector.Unprotect("garage", protectedToken) == token.Raw).Should().BeTrue();
    }

    [Fact]
    public void A_token_protected_with_other_keys_is_refused_naming_the_pool_and_the_rotation()
    {
        var foreign = new PoolTokenProtector(new EphemeralDataProtectionProvider()).Protect(PoolTokens.Generate());
        var protector = new PoolTokenProtector(new EphemeralDataProtectionProvider());

        var act = () => protector.Unprotect("garage", foreign);

        var refused = act.Should().Throw<PoolTokenUnreadableException>().Which;
        refused.PoolId.Should().Be("garage");
        refused.Message.Should().Contain("'garage'").And.Contain("Rotate the pool's token");
    }

    [Fact]
    public void A_token_protected_for_another_purpose_with_the_same_keys_is_refused()
    {
        var provider = new EphemeralDataProtectionProvider();
        var otherPurpose = provider.CreateProtector("Reeve.SomethingElse").Protect(PoolTokens.Generate().Raw);

        var act = () => new PoolTokenProtector(provider).Unprotect("garage", otherPurpose);

        act.Should().Throw<PoolTokenUnreadableException>();
    }
}
