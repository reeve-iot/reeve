using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class LoginStepFlowTests
{
    private const string GoodAddress = "https://home.example.com";

    private static readonly OidcProviderSummaryResponse Authentik =
        new(Guid.Parse("11111111-1111-4111-8111-111111111111"), "Authentik");

    private static readonly OidcProviderSummaryResponse Zulu =
        new(Guid.Parse("22222222-2222-4222-8222-222222222222"), "Zulu");

    internal static SessionService BuildSessionService(FakeAuthApiClient authApi, FakeCookieSessionStore? cookieStore = null) =>
        new(authApi, new FakeApiConfigurationStore(), cookieStore ?? new FakeCookieSessionStore(), new ChallengeBinding());

    private static LoginViewModel BuildViewModel(
        FakeAuthApiClient authApi,
        IAppNavigator? navigator = null,
        TwoFactorChallengeState? challengeState = null,
        FakeCookieSessionStore? cookieStore = null) =>
        new(
            BuildSessionService(authApi, cookieStore),
            navigator ?? new FakeNavigator(),
            new FakeBootstrapPasswordFlowState(),
            challengeState ?? new TwoFactorChallengeState(),
            new ChallengeBinding());

    [Fact]
    public async Task InitializeAsync_should_open_on_the_address_step_and_ask_the_network_nothing()
    {
        var authApi = new FakeAuthApiClient();
        var sut = BuildViewModel(authApi);

        await sut.InitializeAsync();

        sut.Step.Should().Be(LoginStep.Address);
        sut.IsAddressStep.Should().BeTrue();
        sut.ShowCredentialForm.Should().BeFalse();
        sut.ShowUnavailableNotice.Should().BeFalse();
        sut.ServerBaseUrl.Should().BeEmpty("the example address is the placeholder, and seeding it as text "
            + "makes an empty field indistinguishable from an answered one");
        authApi.LoginOptionsCalls.Should().Be(0);
    }

    [Fact]
    public async Task Opening_should_prefill_a_server_the_operator_has_configured()
    {
        var authApi = new FakeAuthApiClient();
        var sessionService = BuildSessionService(authApi);
        await sessionService.SetBaseUrlAsync("https://reeve.example.local");
        var sut = new LoginViewModel(
            sessionService, new FakeNavigator(), new FakeBootstrapPasswordFlowState(),
            new TwoFactorChallengeState(), new ChallengeBinding());

        await sut.InitializeAsync();

        sut.ServerBaseUrl.Should().Be("https://reeve.example.local");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-server")]
    [InlineData("ht!tp://x")]
    [InlineData("ftp://home.example.com")]
    [InlineData("http://")]
    public async Task ContinueCommand_should_refuse_to_leave_the_address_step_without_a_usable_address(string address)
    {
        var authApi = new FakeAuthApiClient();
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = address;

        await sut.ContinueCommand.ExecuteAsync(null);

        sut.Step.Should().Be(LoginStep.Address);
        sut.ShowCredentialForm.Should().BeFalse();
        sut.ShowUnavailableNotice.Should().BeFalse();
        sut.ErrorMessage.Should().NotBeEmpty();
        authApi.LoginOptionsCalls.Should().Be(0);
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task SignInCommand_should_do_nothing_at_all_while_the_address_step_is_still_open()
    {
        var loginCalls = 0;
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) =>
            {
                loginCalls++;
                return Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));
            }
        };
        var navigator = new FakeNavigator();
        var sut = BuildViewModel(authApi, navigator);
        await sut.InitializeAsync();
        sut.UserName = "alex";
        sut.Password = "password";

        await sut.SignInCommand.ExecuteAsync(null);

        loginCalls.Should().Be(0);
        navigator.LastRoute.Should().BeNull();
        sut.Step.Should().Be(LoginStep.Address);
    }

    [Fact]
    public async Task ContinueCommand_should_show_the_credential_form_when_the_server_offers_local_login_only()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, []))
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;

        await sut.ContinueCommand.ExecuteAsync(null);

        sut.Step.Should().Be(LoginStep.Credentials);
        sut.ShowCredentialForm.Should().BeTrue();
        sut.ShowUnavailableNotice.Should().BeFalse();
        sut.UnavailableMessage.Should().BeEmpty();
        sut.ErrorMessage.Should().BeEmpty();
        sut.OidcProviders.Should().BeEmpty();
        authApi.LoginOptionsCalls.Should().Be(1);

        sut.ShowOidcProviders.Should().BeFalse("there is nothing to offer, and saying so is the deficiency report");
        sut.OidcCaption.Should().BeEmpty();
        sut.HelperMessage.Should().NotContainEquivalentOf("provider");
        sut.HelperMessage.Should().NotContainEquivalentOf("oidc");
    }

    [Fact]
    public async Task ContinueCommand_should_offer_the_providers_ALONGSIDE_the_form_when_local_login_also_works()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [Zulu, Authentik]))
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;

        await sut.ContinueCommand.ExecuteAsync(null);

        sut.OidcProviders.Select(provider => provider.Name).Should().Equal("Authentik", "Zulu");

        sut.ShowCredentialForm.Should().BeTrue("this server still takes a password");
        sut.ShowOidcProviders.Should().BeTrue("and it also takes an identity provider, which the user cannot see "
            + "unless the rows render");
        sut.OidcCaption.Should().Be(
            LoginViewModel.OidcAlternativeCaption,
            "with a form above them the rows are an ALTERNATIVE, and an unlabelled second cluster of buttons "
            + "under a password box reads as part of the form");
        sut.ShowUnavailableNotice.Should().BeFalse("nothing is unavailable here");
        sut.UnavailableMessage.Should().BeEmpty();

        sut.HelperMessage.Should().Contain(GoodAddress);
        foreach (var word in new[] { "oidc", "identity provider", "external", "Authentik", "Zulu" })
        {
            sut.HelperMessage.Should().NotContainEquivalentOf(word);
            sut.ErrorMessage.Should().NotContainEquivalentOf(word);
        }

        sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task ContinueCommand_should_offer_the_providers_INSTEAD_of_a_form_when_the_server_disabled_local_login()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(false, [Authentik]))
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;

        await sut.ContinueCommand.ExecuteAsync(null);

        sut.Step.Should().Be(LoginStep.Credentials);
        sut.ShowCredentialForm.Should().BeFalse();
        sut.ShowOidcProviders.Should().BeTrue();
        sut.OidcProviders.Select(provider => provider.Name).Should().Equal("Authentik");
        sut.OidcCaption.Should().Be(
            LoginViewModel.OidcOnlyCaption,
            "with no form above them the rows are not an alternative to anything — they are the sign-in");

        sut.ShowUnavailableNotice.Should().BeFalse(
            "there is nothing unavailable: this server accepts a sign-in and this app can complete it");
        sut.UnavailableMessage.Should().BeEmpty();
        sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task ContinueCommand_should_say_so_when_the_server_offers_no_way_in_at_all()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(false, []))
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;

        await sut.ContinueCommand.ExecuteAsync(null);

        sut.ShowCredentialForm.Should().BeFalse();
        sut.ShowOidcProviders.Should().BeFalse();
        sut.ShowUnavailableNotice.Should().BeTrue();
        sut.UnavailableMessage.Should().Be(LoginViewModel.NoSignInMethodMessage);
    }

    [Fact]
    public void The_two_provider_captions_must_not_be_the_same_string()
    {
        LoginViewModel.OidcAlternativeCaption.Should().NotBe(LoginViewModel.OidcOnlyCaption);
        LoginViewModel.OidcAlternativeCaption.Should().NotBeEmpty();
        LoginViewModel.OidcOnlyCaption.Should().NotBeEmpty();
        LoginViewModel.NoSignInMethodMessage.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ContinueCommand_should_keep_the_user_on_the_address_step_when_login_options_fails()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => throw new HttpRequestException("Connection refused (home.example.com:443)")
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;

        await sut.ContinueCommand.ExecuteAsync(null);

        sut.Step.Should().Be(LoginStep.Address);
        sut.ShowCredentialForm.Should().BeFalse();
        sut.ShowUnavailableNotice.Should().BeFalse();
        sut.ErrorMessage.Should().StartWith(LoginViewModel.LoginOptionsFailedMessage);
        sut.ErrorMessage.Should().Contain("Connection refused");
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task ContinueCommand_should_report_a_server_side_refusal_of_login_options_too()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => throw new ApiException(404, "Not Found")
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;

        await sut.ContinueCommand.ExecuteAsync(null);

        sut.Step.Should().Be(LoginStep.Address);
        sut.ErrorMessage.Should().StartWith(LoginViewModel.LoginOptionsFailedMessage);
        sut.ErrorMessage.Should().Contain("Not Found");
    }

    [Fact]
    public async Task BackToAddressCommand_should_reopen_the_address_step_and_drop_the_typed_password()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [Authentik]))
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;
        await sut.ContinueCommand.ExecuteAsync(null);
        sut.Password = "hunter2";

        sut.BackToAddressCommand.Execute(null);

        sut.Step.Should().Be(LoginStep.Address);
        sut.ShowCredentialForm.Should().BeFalse();
        sut.ShowUnavailableNotice.Should().BeFalse();
        sut.ServerBaseUrl.Should().Be(GoodAddress, "the address is what the user came back to edit");
        sut.Password.Should().BeEmpty();
        sut.OidcProviders.Should().BeEmpty();
        sut.UnavailableMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task BackToAddressCommand_should_be_reachable_from_the_form_less_oidc_only_case()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(false, [Authentik]))
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;
        await sut.ContinueCommand.ExecuteAsync(null);
        sut.ShowCredentialForm.Should().BeFalse();
        sut.ShowOidcProviders.Should().BeTrue();

        sut.BackToAddressCommand.Execute(null);

        sut.Step.Should().Be(LoginStep.Address);
        sut.IsAddressStep.Should().BeTrue();
        sut.ShowUnavailableNotice.Should().BeFalse();
        sut.UnavailableMessage.Should().BeEmpty();
        sut.ShowOidcProviders.Should().BeFalse("the previous server's providers must not decide the next screen");
        sut.OidcCaption.Should().BeEmpty();
    }

    [Fact]
    public async Task ContinueCommand_should_re_ask_a_second_address_rather_than_reuse_the_first_answer()
    {
        var addresses = new List<string>();
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (baseUrl, _) =>
            {
                addresses.Add(baseUrl);
                return Task.FromResult(baseUrl.Contains("locked", StringComparison.Ordinal)
                    ? new LoginOptionsResponse(false, [Authentik])
                    : new LoginOptionsResponse(true, []));
            }
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = "https://locked.example.com";
        await sut.ContinueCommand.ExecuteAsync(null);
        sut.ShowCredentialForm.Should().BeFalse();

        sut.BackToAddressCommand.Execute(null);
        sut.ServerBaseUrl = GoodAddress;
        await sut.ContinueCommand.ExecuteAsync(null);

        sut.ShowCredentialForm.Should().BeTrue();
        sut.ShowUnavailableNotice.Should().BeFalse();
        sut.UnavailableMessage.Should().BeEmpty();
        addresses.Should().Equal("https://locked.example.com", GoodAddress);
    }

    [Fact]
    public async Task The_two_factor_handover_should_still_work_when_the_password_is_typed_on_step_two()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [])),
            LoginHandler = (_, _, _) => Task.FromResult(
                new LoginClientResponse(false, true, "challenge-token-abc123", null, ["totp", "backup_code"]))
        };
        var navigator = new FakeNavigator();
        var challengeState = new TwoFactorChallengeState();
        var sut = BuildViewModel(authApi, navigator, challengeState, cookieStore);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;

        await sut.ContinueCommand.ExecuteAsync(null);
        sut.ShowCredentialForm.Should().BeTrue();
        sut.UserName = "alex";
        sut.Password = "password";
        await sut.SignInCommand.ExecuteAsync(null);

        navigator.LastRoute.Should().Be("two-factor-challenge");
        navigator.TwoFactorChallengeNavigations.Should().Be(1);
        challengeState.IsPending.Should().BeTrue();
        challengeState.ChallengeToken.Should().Be("challenge-token-abc123");
        challengeState.AvailableMethods.Should().Equal("totp", "backup_code");
        cookieStore.PersistCalls.Should().Be(0);
        sut.Password.Should().BeEmpty();
        sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task Re_entering_the_sign_in_screen_must_not_render_a_form_a_previous_answer_authorised()
    {
        var localLoginEnabled = true;
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(
                localLoginEnabled
                    ? new LoginOptionsResponse(true, [])
                    : new LoginOptionsResponse(false, [Authentik]))
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;
        await sut.ContinueCommand.ExecuteAsync(null);
        sut.ShowCredentialForm.Should().BeTrue("the server accepted local sign-in when it was asked");

        localLoginEnabled = false;

        await sut.InitializeAsync();

        sut.ShowCredentialForm.Should().BeFalse(
            "a localLoginEnabled fetched during a session that has since ended must not be able to put a form "
            + "in front of someone this server will refuse");
        sut.Step.Should().Be(LoginStep.Address);
        sut.ShowUnavailableNotice.Should().BeFalse(
            "and it must not assert the opposite either — nothing is known about this server yet on this visit");
        authApi.LoginOptionsCalls.Should().Be(
            1,
            "the stale answer is discarded, not refreshed: re-entry stays off the network, as it has been since "
            + "the two-step split");

        await sut.ContinueCommand.ExecuteAsync(null);

        authApi.LoginOptionsCalls.Should().Be(2);
        sut.ShowCredentialForm.Should().BeFalse();
        sut.ShowOidcProviders.Should().BeTrue();
        sut.OidcCaption.Should().Be(LoginViewModel.OidcOnlyCaption);
        sut.ShowUnavailableNotice.Should().BeFalse();
    }

    [Fact]
    public async Task Re_entering_the_sign_in_screen_keeps_the_address_and_drops_everything_the_last_visit_decided()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [Authentik, Zulu]))
        };
        var sut = BuildViewModel(authApi);
        await sut.InitializeAsync();
        sut.ServerBaseUrl = GoodAddress;
        await sut.ContinueCommand.ExecuteAsync(null);
        sut.UserName = "alex";
        sut.Password = "hunter2";
        sut.OidcProviders.Should().NotBeEmpty();
        sut.HelperMessage.Should().NotBeEmpty();

        await sut.InitializeAsync();

        sut.ServerBaseUrl.Should().Be(
            GoodAddress,
            "the address is read back from the session, so step one opens already filled in and the user taps "
            + "Continue rather than retyping a URL the app already knows");
        sut.Step.Should().Be(LoginStep.Address);
        sut.LocalLoginEnabled.Should().BeTrue("the flag is back at its never-rendered default, not a held answer");
        sut.OidcProviders.Should().BeEmpty();
        sut.UserName.Should().BeEmpty("the next person at this phone may not be the last one");
        sut.Password.Should().BeEmpty();
        sut.HelperMessage.Should().BeEmpty("it named a server this visit has not confirmed");
        sut.UnavailableMessage.Should().BeEmpty();
        sut.OidcCaption.Should().BeEmpty("the caption is the rows' visibility, and the rows belong to an answer "
            + "that has been discarded");
        sut.ShowOidcProviders.Should().BeFalse();
        sut.ErrorMessage.Should().BeEmpty();
    }
}
