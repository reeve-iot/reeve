using AwesomeAssertions;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class TwoFactorChallengeStateTests
{
    [Fact]
    public void Begin_parks_the_token_and_the_methods_the_server_listed()
    {
        var state = new TwoFactorChallengeState();

        state.Begin("challenge-token-abc123", ["totp", "webauthn", "backup_code"]);

        state.IsPending.Should().BeTrue();
        state.ChallengeToken.Should().Be("challenge-token-abc123");
        state.AvailableMethods.Should().Equal(
            new[] { "totp", "webauthn", "backup_code" },
            "the server's order is the order the chooser offers them in");
    }

    [Fact]
    public void Begin_over_a_parked_challenge_displaces_it_whole()
    {
        var state = new TwoFactorChallengeState();
        state.Begin("first-challenge", ["totp", "webauthn", "backup_code"]);

        state.Begin("second-challenge", availableMethods: null);

        state.IsPending.Should().BeTrue();
        state.ChallengeToken.Should().Be(
            "second-challenge",
            "the newest sign-in attempt owns the slot; the first challenge simply stops being redeemable");
        state.AvailableMethods.Should().Equal(
            new[] { "totp" },
            "the displaced challenge's factor list must go with it — keeping it would offer the new account the " +
            "old one's enrolled factors");
    }

    [Fact]
    public void Begin_reads_a_missing_method_list_as_authenticator_app_only()
    {
        var state = new TwoFactorChallengeState();

        state.Begin("challenge-token-abc123", availableMethods: null);

        state.AvailableMethods.Should().Equal("totp");
    }

    [Fact]
    public void Begin_reads_an_empty_method_list_as_authenticator_app_only()
    {
        var state = new TwoFactorChallengeState();

        state.Begin("challenge-token-abc123", []);

        state.AvailableMethods.Should().Equal("totp");
    }

    [Fact]
    public void Begin_copies_the_method_list_instead_of_aliasing_the_response()
    {
        var methods = new List<string> { "totp" };
        var state = new TwoFactorChallengeState();

        state.Begin("challenge-token-abc123", methods);
        methods.Add("backup_code");

        state.AvailableMethods.Should().Equal("totp");
    }

    [Fact]
    public void Clear_drops_the_token_and_the_methods()
    {
        var state = new TwoFactorChallengeState();
        state.Begin("challenge-token-abc123", ["totp", "backup_code"]);

        state.Clear();

        state.IsPending.Should().BeFalse();
        state.ChallengeToken.Should().BeNull();
        state.AvailableMethods.Should().BeEmpty();
    }

    [Fact]
    public void Clear_is_idempotent()
    {
        var state = new TwoFactorChallengeState();

        var act = () => { state.Clear(); state.Clear(); };

        act.Should().NotThrow();
        state.IsPending.Should().BeFalse();
    }
}
