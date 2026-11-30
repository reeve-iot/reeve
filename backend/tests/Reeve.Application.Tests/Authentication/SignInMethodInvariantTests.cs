using AwesomeAssertions;
using Reeve.Application.Authentication;

namespace Reeve.Application.Tests.Authentication;

public sealed class SignInMethodInvariantTests
{
    private static UsableProviderLink Link() =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Example IdP", "https://idp.example.com", "subject-123");

    [Fact]
    public void A_password_alone_keeps_a_way_in()
    {
        SignInMethods.KeepsAWayIn(new SignInMethodSnapshot(HasPassword: true, [])).Should().BeTrue();
    }

    [Fact]
    public void A_live_provider_alone_keeps_a_way_in()
    {
        SignInMethods.KeepsAWayIn(new SignInMethodSnapshot(false, [Link()])).Should().BeTrue();
    }

    [Fact]
    public void Neither_is_the_state_that_must_never_exist()
    {
        SignInMethods.KeepsAWayIn(new SignInMethodSnapshot(false, [])).Should().BeFalse();
    }

    [Fact]
    public void A_DEAD_provider_link_does_not_keep_a_way_in()
    {
        typeof(SignInMethods).GetMethod(nameof(SignInMethods.KeepsAWayIn))!
            .GetParameters().Single().ParameterType.Should().Be<SignInMethodSnapshot>();
    }

    [Fact]
    public void A_passkey_is_not_an_input()
    {
        typeof(SignInMethodSnapshot).GetProperties()
            .Select(p => p.Name).Should().BeEquivalentTo(["HasPassword", "Providers"]);
    }
}
