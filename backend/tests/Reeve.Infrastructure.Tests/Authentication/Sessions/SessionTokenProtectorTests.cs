using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Reeve.Infrastructure.Authentication.Sessions;

namespace Reeve.Infrastructure.Tests.Authentication.Sessions;

public sealed class SessionTokenProtectorTests
{
    [Fact]
    public void A_protected_refresh_token_is_read_back_and_not_stored_in_clear()
    {
        var protector = new SessionTokenProtector(new EphemeralDataProtectionProvider());

        var stored = protector.Protect("refresh-token");

        stored.Should().NotContain("refresh-token");
        protector.Unprotect(stored).Should().Be("refresh-token");
    }

    [Fact]
    public void A_token_protected_with_a_lost_key_ring_reads_as_none()
    {
        var stored = new SessionTokenProtector(new EphemeralDataProtectionProvider()).Protect("refresh-token");

        new SessionTokenProtector(new EphemeralDataProtectionProvider()).Unprotect(stored).Should().BeNull();
    }

    [Fact]
    public void A_damaged_token_reads_as_none()
    {
        new SessionTokenProtector(new EphemeralDataProtectionProvider()).Unprotect("not a protected value").Should().BeNull();
    }
}
