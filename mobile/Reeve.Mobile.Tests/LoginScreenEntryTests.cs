using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class LoginScreenEntryTests
{
    private const string GoodAddress = "https://home.example.com";

    private static readonly OidcProviderSummaryResponse Authentik =
        new(Guid.Parse("11111111-1111-4111-8111-111111111111"), "Authentik");

    private static LoginViewModel BuildViewModel(
        FakeAuthApiClient authApi,
        IAppNavigator? navigator = null,
        TwoFactorChallengeState? challengeState = null,
        ChallengeBinding? challengeBinding = null)
    {
        var binding = challengeBinding ?? new ChallengeBinding();
        return new(
            new SessionService(authApi, new FakeApiConfigurationStore(), new FakeCookieSessionStore(), binding),
            navigator ?? new FakeNavigator(),
            new FakeBootstrapPasswordFlowState(),
            challengeState ?? new TwoFactorChallengeState(),
            binding);
    }

    private static async Task<LoginViewModel> OnStepTwoWithATypedUserNameAsync(FakeAuthApiClient authApi)
    {
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;
        await sut.ContinueCommand.ExecuteAsync(null);
        sut.Step.Should().Be(LoginStep.Credentials, "the scenario starts on step two or it proves nothing");
        sut.UserName = "alex";
        return sut;
    }

    [Fact]
    public async Task A_re_asserted_entry_leaves_step_two_exactly_as_the_user_left_it()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [Authentik]))
        };
        var sut = await OnStepTwoWithATypedUserNameAsync(authApi);
        var helper = sut.HelperMessage;

        await sut.EnterAsync(LoginScreenEntry.Reasserted);

        sut.Step.Should().Be(
            LoginStep.Credentials,
            "the sign-in screen was already what the user was looking at — re-asserting it is not an arrival, "
            + "and dropping them back on the address step is a step they never asked to take");
        sut.UserName.Should().Be(
            "alex",
            "nothing about this raise says a different person is holding the phone; the username is the one "
            + "thing 'Use a different server' deliberately keeps");
        sut.ShowCredentialForm.Should().BeTrue();
        sut.LocalLoginEnabled.Should().BeTrue("the answer that authorised this form was fetched on THIS visit");
        sut.OidcProviders.Should().ContainSingle();
        sut.HelperMessage.Should().Be(helper, "it still names the server this visit confirmed");
        authApi.LoginOptionsCalls.Should().Be(
            1,
            "a re-assert must not owe a second login-options round trip — the answer in hand was fetched "
            + "moments ago against this very address");
    }

    [Fact]
    public async Task Abandoning_the_two_factor_challenge_returns_to_the_sign_in_form_not_the_address_step()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [])),
            LoginHandler = (_, _, _) => Task.FromResult(
                new LoginClientResponse(false, true, "challenge-token-abc123", null, ["totp"]))
        };
        var sut = await OnStepTwoWithATypedUserNameAsync(authApi);
        sut.Password = "password";
        await sut.SignInCommand.ExecuteAsync(null);
        sut.Password.Should().BeEmpty("the handover clears it before the challenge is pushed");

        await sut.EnterAsync(LoginScreenEntry.Reasserted);

        sut.Step.Should().Be(
            LoginStep.Credentials,
            "the button says 'Back to sign in', and the sign-in form is step two");
        sut.ShowCredentialForm.Should().BeTrue();
        sut.UserName.Should().Be("alex", "abandoning a challenge must not cost the username as well");
        sut.Password.Should().BeEmpty("and it must not resurrect the password either");
        authApi.LoginOptionsCalls.Should().Be(1, "nor a fresh round trip to re-learn what this server accepts");
    }

    [Fact]
    public async Task A_session_ended_entry_still_discards_everything_the_previous_visit_decided()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [Authentik]))
        };
        var sut = await OnStepTwoWithATypedUserNameAsync(authApi);
        sut.Password = "hunter2";

        await sut.EnterAsync(LoginScreenEntry.SessionEnded);

        sut.Step.Should().Be(LoginStep.Address);
        sut.ShowCredentialForm.Should().BeFalse(
            "a localLoginEnabled fetched during a session that has since ended must not be able to put a form "
            + "in front of someone this server will refuse");
        sut.LocalLoginEnabled.Should().BeTrue("back at the never-rendered default, not a held answer");
        sut.OidcProviders.Should().BeEmpty();
        sut.UserName.Should().BeEmpty("the next person at this phone may not be the last one");
        sut.Password.Should().BeEmpty();
        sut.HelperMessage.Should().BeEmpty();
        sut.ServerBaseUrl.Should().Be(
            GoodAddress,
            "the address survives — returning to step one is only acceptable because it costs a tap, not a "
            + "retyped self-hosted URL");
        authApi.LoginOptionsCalls.Should().Be(1, "the stale answer is discarded, not refreshed");
    }

    [Fact]
    public async Task InitializeAsync_is_the_session_ended_entry()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [Authentik]))
        };
        var viaInitialize = await OnStepTwoWithATypedUserNameAsync(authApi);
        var viaEnter = await OnStepTwoWithATypedUserNameAsync(authApi);

        await viaInitialize.InitializeAsync();
        await viaEnter.EnterAsync(LoginScreenEntry.SessionEnded);

        viaInitialize.Step.Should().Be(viaEnter.Step);
        viaInitialize.UserName.Should().Be(viaEnter.UserName).And.BeEmpty();
        viaInitialize.LocalLoginEnabled.Should().Be(viaEnter.LocalLoginEnabled);
        viaInitialize.OidcProviders.Count.Should().Be(viaEnter.OidcProviders.Count).And.Be(0);
        viaInitialize.HelperMessage.Should().Be(viaEnter.HelperMessage).And.BeEmpty();
    }

    private static async Task<LoginViewModel> WithATwoFactorChallengeParkedAsync(
        TwoFactorChallengeState state,
        ChallengeBinding binding)
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [])),
            LoginHandler = (_, _, _) => Task.FromResult(
                new LoginClientResponse(false, true, "challenge-token-abc123", null, ["totp"]))
        };
        var sut = BuildViewModel(authApi, challengeState: state, challengeBinding: binding);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;
        await sut.ContinueCommand.ExecuteAsync(null);
        sut.UserName = "alex";
        sut.Password = "password";
        await sut.SignInCommand.ExecuteAsync(null);

        state.IsPending.Should().BeTrue("the scenario starts with a parked challenge or it proves nothing");
        binding.Verifier.Should().NotBeNull("and with the verifier that login minted for it");
        return sut;
    }

    [Fact]
    public async Task A_session_ended_entry_sweeps_a_challenge_and_a_verifier_nobody_finished()
    {
        var state = new TwoFactorChallengeState();
        var binding = new ChallengeBinding();
        var sut = await WithATwoFactorChallengeParkedAsync(state, binding);

        await sut.EnterAsync(LoginScreenEntry.SessionEnded);

        state.IsPending.Should().BeFalse(
            "the next person holding this phone must not inherit a parked challenge from the last one");
        state.ChallengeToken.Should().BeNull("the token IS the bearer credential; an empty flag over a live token "
            + "is the leak, not the cure");
        state.AvailableMethods.Should().BeEmpty();
        binding.Verifier.Should().BeNull(
            "the verifier is the challenge's other half and the two are only ever dropped together");
    }

    [Fact]
    public async Task A_re_asserted_entry_leaves_a_live_challenge_alone()
    {
        var state = new TwoFactorChallengeState();
        var binding = new ChallengeBinding();
        var sut = await WithATwoFactorChallengeParkedAsync(state, binding);
        var minted = binding.Verifier;

        await sut.EnterAsync(LoginScreenEntry.Reasserted);

        state.IsPending.Should().BeTrue("the user is standing on the challenge screen this raise did not disturb");
        state.ChallengeToken.Should().Be("challenge-token-abc123");
        binding.Verifier.Should().Be(minted, "unbinding a live challenge fails it closed with no way back");
    }

    [Fact]
    public void The_default_entry_kind_is_the_destructive_one()
    {
        default(LoginScreenEntry).Should().Be(
            LoginScreenEntry.SessionEnded,
            "not knowing why the sign-in screen is being shown must cost the form, never the correctness of "
            + "what it renders");
    }
}
