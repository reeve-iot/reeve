using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class AuthenticationViewModelTests
{
    private static readonly OidcProviderSummaryResponse Authentik =
        new(Guid.Parse("11111111-1111-4111-8111-111111111111"), "Authentik");

    private static SessionService BuildSessionService(
        FakeAuthApiClient authApi,
        FakeCookieSessionStore? cookieStore = null,
        ChallengeBinding? challengeBinding = null,
        FakeOidcAuthenticator? oidcAuthenticator = null)
    {
        cookieStore ??= new FakeCookieSessionStore();

        return new SessionService(
            authApi,
            new FakeApiConfigurationStore(),
            cookieStore,
            challengeBinding ?? new ChallengeBinding(),
            oidcAuthenticator);
    }

    private static async Task<LoginViewModel> AtTheProviderStepAsync(
        FakeAuthApiClient authApi,
        FakeNavigator navigator,
        FakeCookieSessionStore cookieStore,
        FakeOidcAuthenticator authenticator,
        ChallengeBinding challengeBinding,
        TwoFactorChallengeState challengeState)
    {
        authApi.LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [Authentik]));

        var sut = new LoginViewModel(
            BuildSessionService(authApi, cookieStore, challengeBinding, authenticator),
            navigator,
            new FakeBootstrapPasswordFlowState(),
            challengeState,
            challengeBinding)
        {
            ServerBaseUrl = "https://reeve.example.local/",
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        return sut;
    }

    [Fact]
    public async Task ContinueCommand_should_load_sorted_oidc_providers_and_keep_the_helper_line_about_the_server()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [
                new(Guid.Parse("22222222-2222-4222-8222-222222222222"), "Zulu"),
                new(Guid.Parse("11111111-1111-4111-8111-111111111111"), "Authentik")
            ]))
        };
        var sessionService = BuildSessionService(authApi);
        var sut = new LoginViewModel(
            sessionService, new FakeNavigator(), new FakeBootstrapPasswordFlowState(), new TwoFactorChallengeState(), new ChallengeBinding());

        await sut.InitializeAsync();
        sut.ServerBaseUrl = "https://reeve.example.local/";
        await sut.ContinueCommand.ExecuteAsync(null);

        sut.OidcProviders.Select(provider => provider.Name).Should().Equal("Authentik", "Zulu");
        sut.HelperMessage.Should().NotContainEquivalentOf(
            "identity provider",
            "this line names the server, and nothing else; the providers are offered by their own rows");
        sut.HelperMessage.Should().NotContainEquivalentOf("oidc");
        sut.HelperMessage.Should().NotContainEquivalentOf("external");
        sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task SignInCommand_should_redirect_to_bootstrap_password_change_when_required()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => Task.FromResult(new LoginClientResponse(true, false, null, null, null))
        };
        var sessionService = BuildSessionService(authApi);
        var navigator = new FakeNavigator();
        var bootstrapState = new FakeBootstrapPasswordFlowState();
        var sut = new LoginViewModel(sessionService, navigator, bootstrapState, new TwoFactorChallengeState(), new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
            UserName = " admin ",
            Password = "ChangeMeNow!123"
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        await sut.SignInCommand.ExecuteAsync(null);

        sessionService.BaseUrl.Should().Be("https://reeve.example.local");
        bootstrapState.IsPending.Should().BeTrue();
        bootstrapState.CurrentPassword.Should().Be("ChangeMeNow!123");
        navigator.LastRoute.Should().Be("change-password");
        sut.IsBusy.Should().BeFalse();
        sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task SignInCommand_should_authenticate_and_navigate_home_on_success()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null))
        };
        var sessionService = BuildSessionService(authApi, cookieStore);
        var navigator = new FakeNavigator();
        var sut = new LoginViewModel(
            sessionService, navigator, new FakeBootstrapPasswordFlowState(), new TwoFactorChallengeState(), new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
            UserName = "alex",
            Password = "password"
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        await sut.SignInCommand.ExecuteAsync(null);

        sessionService.IsAuthenticated.Should().BeTrue();
        cookieStore.HasPersistedCookie.Should().BeTrue("a successful login persists the session cookie for restart survival");
        navigator.LastRoute.Should().Be("home");
        sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task SignInCommand_should_surface_invalid_credentials_without_authenticating()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => throw new ApiException(401, "Invalid credentials")
        };
        var sessionService = BuildSessionService(authApi);
        var navigator = new FakeNavigator();
        var sut = new LoginViewModel(
            sessionService, navigator, new FakeBootstrapPasswordFlowState(), new TwoFactorChallengeState(), new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
            UserName = "alex",
            Password = "wrong"
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        await sut.SignInCommand.ExecuteAsync(null);

        sessionService.IsAuthenticated.Should().BeFalse();
        sut.ErrorMessage.Should().Be("Invalid credentials");
        navigator.LastRoute.Should().BeNull();
    }

    [Fact]
    public async Task SignInWithOidcCommand_should_sign_in_and_navigate_home()
    {
        var navigator = new FakeNavigator();
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient();
        var authenticator = new FakeOidcAuthenticator
        {
            CallbackUri = new Uri("dev.reeve-iot.mobile://auth-callback?handoff=handoff-token-abc"),
        };
        var sut = await AtTheProviderStepAsync(
            authApi, navigator, cookieStore, authenticator, new ChallengeBinding(), new TwoFactorChallengeState());

        await sut.SignInWithOidcCommand.ExecuteAsync(Authentik);

        navigator.LastRoute.Should().Be("home");
        cookieStore.HasPersistedCookie.Should().BeTrue(
            "external sign-in must leave the same durable session a local sign-in does");
        sut.ErrorMessage.Should().BeEmpty();
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task SignInWithOidcCommand_should_park_the_challenge_and_route_to_the_two_factor_screen()
    {
        var navigator = new FakeNavigator();
        var cookieStore = new FakeCookieSessionStore();
        var challengeState = new TwoFactorChallengeState();
        var challengeBinding = new ChallengeBinding();
        var authApi = new FakeAuthApiClient
        {
            NativeExchangeHandler = (_, _, _) => Task.FromResult(
                new LoginClientResponse(false, true, "challenge-abc", null, ["totp"])),
        };
        var authenticator = new FakeOidcAuthenticator
        {
            CallbackUri = new Uri("dev.reeve-iot.mobile://auth-callback?handoff=handoff-token-abc"),
        };
        var sut = await AtTheProviderStepAsync(
            authApi, navigator, cookieStore, authenticator, challengeBinding, challengeState);

        await sut.SignInWithOidcCommand.ExecuteAsync(Authentik);

        navigator.LastRoute.Should().Be(
            "two-factor-challenge",
            "the OIDC path must inherit the challenge screen rather than growing a second implementation");
        navigator.TwoFactorChallengeNavigations.Should().Be(1);
        challengeState.IsPending.Should().BeTrue();
        challengeState.ChallengeToken.Should().Be("challenge-abc");
        challengeState.AvailableMethods.Should().Equal("totp");

        cookieStore.PersistCalls.Should().Be(
            0, "nothing may be persisted until the second factor has actually been verified");

        authenticator.LastStartUri.Should().NotBeNull("the browser leg has to have been opened at all");
        var bindingChallenge = authenticator.LastStartUri!.Query
            .TrimStart('?')
            .Split('&')
            .Select(pair => pair.Split('=', 2))
            .Where(parts => parts.Length == 2 && parts[0] == "bindingChallenge")
            .Select(parts => Uri.UnescapeDataString(parts[1]))
            .SingleOrDefault();
        bindingChallenge.Should().NotBeNullOrWhiteSpace();
        challengeBinding.Verifier.Should().NotBeNullOrWhiteSpace(
            "the verifier the challenge was bound to must survive into the screen that redeems it");
        OidcBindingChallenge.Compute(challengeBinding.Verifier!).Should().Be(
            bindingChallenge,
            "a verifier that does not hash to the commitment the backend stored redeems nothing — every native "
            + "OIDC second factor would 401 challenge_expired on a challenge that had not expired");

        sut.ErrorMessage.Should().BeEmpty();
        sut.IsBusy.Should().BeFalse("the screen must be usable again either way");
    }

    [Fact]
    public async Task SignInWithOidcCommand_should_say_plainly_when_the_user_backs_out_of_the_browser()
    {
        var navigator = new FakeNavigator();
        var cookieStore = new FakeCookieSessionStore();
        var authenticator = new FakeOidcAuthenticator
        {
            Fault = () => new TaskCanceledException("A task was canceled."),
        };
        var sut = await AtTheProviderStepAsync(
            new FakeAuthApiClient(), navigator, cookieStore, authenticator,
            new ChallengeBinding(), new TwoFactorChallengeState());

        await sut.SignInWithOidcCommand.ExecuteAsync(Authentik);

        sut.ErrorMessage.Should().Be(
            LoginViewModel.ExternalSignInCancelledMessage,
            "the catch-all would otherwise echo \"A task was canceled.\" at a user who simply pressed Back");
        sut.ErrorMessage.Should().NotContainEquivalentOf("task was canceled");
        navigator.LastRoute.Should().BeNull();
        sut.IsBusy.Should().BeFalse("the login screen must be usable again after a cancellation");
    }

    [Fact]
    public async Task SignInWithOidcCommand_should_name_a_timeout_rather_than_blame_the_user_for_cancelling()
    {
        var authApi = new FakeAuthApiClient
        {
            NativeExchangeHandler = (_, _, _) =>
                throw new TaskCanceledException("A task was canceled.", new TimeoutException()),
        };
        var navigator = new FakeNavigator();
        var sut = await AtTheProviderStepAsync(
            authApi,
            navigator,
            new FakeCookieSessionStore(),
            new FakeOidcAuthenticator
            {
                CallbackUri = new Uri("dev.reeve-iot.mobile://auth-callback?handoff=handoff-token-abc"),
            },
            new ChallengeBinding(),
            new TwoFactorChallengeState());

        await sut.SignInWithOidcCommand.ExecuteAsync(Authentik);

        sut.ErrorMessage.Should().Be(LoginViewModel.ServerTimedOutMessage);
        sut.ErrorMessage.Should().NotBe(
            LoginViewModel.ExternalSignInCancelledMessage,
            "the user completed the IdP round trip and pressed nothing — the server stalled");
        sut.ErrorMessage.Should().NotContainEquivalentOf("task was canceled");
        navigator.LastRoute.Should().BeNull();
        sut.IsBusy.Should().BeFalse("the login screen must be usable again after a timeout");
    }

    [Fact]
    public async Task SignInCommand_should_name_a_timeout_rather_than_echo_the_frameworks_own_sentence()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => throw new TaskCanceledException(
                "The request was canceled due to the configured HttpClient.Timeout of 130 seconds elapsing.",
                new TimeoutException()),
        };
        var sessionService = BuildSessionService(authApi);
        var navigator = new FakeNavigator();
        var sut = new LoginViewModel(
            sessionService, navigator, new FakeBootstrapPasswordFlowState(), new TwoFactorChallengeState(), new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
            UserName = "alex",
            Password = "password"
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        await sut.SignInCommand.ExecuteAsync(null);

        sut.ErrorMessage.Should().Be(
            LoginViewModel.ServerTimedOutMessage,
            "a stalled server is the same fact on both legs and must read the same way on both");
        sut.ErrorMessage.Should().NotContainEquivalentOf(
            "HttpClient.Timeout",
            "the catch-all put the framework's own sentence — seconds, type name and all — on the login screen");
        sut.ErrorMessage.Should().NotContainEquivalentOf("was canceled");
        sessionService.IsAuthenticated.Should().BeFalse();
        navigator.LastRoute.Should().BeNull();
        sut.IsBusy.Should().BeFalse("the login screen must be usable again after a timeout");
    }

    [Fact]
    public async Task ContinueCommand_should_name_a_timeout_rather_than_echo_the_frameworks_own_sentence()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => throw new TaskCanceledException(
                "The request was canceled due to the configured HttpClient.Timeout of 130 seconds elapsing.",
                new TimeoutException()),
        };
        var sut = new LoginViewModel(
            BuildSessionService(authApi), new FakeNavigator(), new FakeBootstrapPasswordFlowState(),
            new TwoFactorChallengeState(), new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
        };

        await sut.ContinueCommand.ExecuteAsync(null);

        sut.ErrorMessage.Should().Be(LoginViewModel.LoginOptionsTimedOutMessage);
        sut.ErrorMessage.Should().NotContainEquivalentOf(
            "HttpClient.Timeout",
            "the appended detail is worth having for a refused port or a bad certificate, and is noise for this");
        sut.ErrorMessage.Should().NotContainEquivalentOf("was canceled");
        sut.Step.Should().Be(LoginStep.Address, "a timeout decided nothing about what step two should show");
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task SignInWithOidcCommand_should_not_show_the_raw_binding_verifier_required_code_to_the_user()
    {
        var authApi = new FakeAuthApiClient
        {
            NativeExchangeHandler = (_, _, _) => throw new ApiException(400, "binding_verifier_required"),
        };
        var sut = await AtTheProviderStepAsync(
            authApi,
            new FakeNavigator(),
            new FakeCookieSessionStore(),
            new FakeOidcAuthenticator
            {
                CallbackUri = new Uri("dev.reeve-iot.mobile://auth-callback?handoff=handoff-token-abc"),
            },
            new ChallengeBinding(),
            new TwoFactorChallengeState());

        await sut.SignInWithOidcCommand.ExecuteAsync(Authentik);

        sut.ErrorMessage.Should().Be(LoginViewModel.BindingUnavailableMessage);
        sut.ErrorMessage.Should().NotContain("binding_verifier_required");
    }

    [Fact]
    public async Task SignInWithOidcCommand_should_still_pass_every_OTHER_api_failure_through_verbatim()
    {
        var authApi = new FakeAuthApiClient
        {
            NativeExchangeHandler = (_, _, _) => throw new ApiException(409, "That external account is already linked."),
        };
        var sut = await AtTheProviderStepAsync(
            authApi,
            new FakeNavigator(),
            new FakeCookieSessionStore(),
            new FakeOidcAuthenticator
            {
                CallbackUri = new Uri("dev.reeve-iot.mobile://auth-callback?handoff=handoff-token-abc"),
            },
            new ChallengeBinding(),
            new TwoFactorChallengeState());

        await sut.SignInWithOidcCommand.ExecuteAsync(Authentik);

        sut.ErrorMessage.Should().Be("That external account is already linked.");
        sut.ErrorMessage.Should().NotBe(LoginViewModel.BindingUnavailableMessage);
    }

    [Fact]
    public async Task SignInWithOidcCommand_should_not_open_a_browser_before_an_address_has_answered()
    {
        var authenticator = new FakeOidcAuthenticator();
        var navigator = new FakeNavigator();
        var sut = new LoginViewModel(
            BuildSessionService(new FakeAuthApiClient(), oidcAuthenticator: authenticator),
            navigator,
            new FakeBootstrapPasswordFlowState(),
            new TwoFactorChallengeState(),
            new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
        };

        await sut.SignInWithOidcCommand.ExecuteAsync(Authentik);

        authenticator.LastStartUri.Should().BeNull("nothing may leave the device before the address step answered");
        navigator.LastRoute.Should().BeNull();
    }

    [Fact]
    public async Task Both_sign_in_paths_route_a_password_change_the_same_way()
    {
        var localNavigator = new FakeNavigator();
        var localApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => Task.FromResult(new LoginClientResponse(true, false, null, null, null)),
        };
        var local = new LoginViewModel(
            BuildSessionService(localApi),
            localNavigator,
            new FakeBootstrapPasswordFlowState(),
            new TwoFactorChallengeState(),
            new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
            UserName = "admin",
            Password = "ChangeMeNow!123",
        };
        await local.ContinueCommand.ExecuteAsync(null);
        await local.SignInCommand.ExecuteAsync(null);

        var oidcNavigator = new FakeNavigator();
        var oidcApi = new FakeAuthApiClient
        {
            NativeExchangeHandler = (_, _, _) => Task.FromResult(new LoginClientResponse(true, false, null, null, null)),
        };
        var oidc = await AtTheProviderStepAsync(
            oidcApi,
            oidcNavigator,
            new FakeCookieSessionStore(),
            new FakeOidcAuthenticator
            {
                CallbackUri = new Uri("dev.reeve-iot.mobile://auth-callback?handoff=handoff-token-abc"),
            },
            new ChallengeBinding(),
            new TwoFactorChallengeState());
        await oidc.SignInWithOidcCommand.ExecuteAsync(Authentik);

        localNavigator.LastRoute.Should().Be("change-password", "the control — this test is worthless if neither moved");
        oidcNavigator.LastRoute.Should().Be(
            localNavigator.LastRoute,
            "one response shape, one branch — the two sign-in paths must not be able to drift");
    }

    [Fact]
    public async Task SubmitCommand_should_require_a_pending_bootstrap_flow_before_submitting()
    {
        var sut = new ChangePasswordViewModel(
            BuildSessionService(new FakeAuthApiClient()),
            new FakeNavigator(),
            new FakeBootstrapPasswordFlowState())
        {
            CurrentPassword = "ChangeMeNow!123",
            NewPassword = "AdminPass!12345",
            ConfirmPassword = "AdminPass!12345"
        };

        await sut.SubmitCommand.ExecuteAsync(null);

        sut.ErrorMessage.Should().Be("The password change session expired. Sign in again.");
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task SubmitCommand_should_change_the_bootstrap_password_clear_state_and_navigate_home()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            ChangePasswordHandler = (_, _, _) => Task.FromResult(TestData.DefaultUser)
        };
        var sessionService = BuildSessionService(authApi, cookieStore);
        var navigator = new FakeNavigator();
        var bootstrapState = new FakeBootstrapPasswordFlowState();
        bootstrapState.Begin("ChangeMeNow!123");
        var sut = new ChangePasswordViewModel(sessionService, navigator, bootstrapState)
        {
            NewPassword = "AdminPass!12345",
            ConfirmPassword = "AdminPass!12345"
        };

        sut.Initialize();
        await sut.SubmitCommand.ExecuteAsync(null);

        sessionService.IsAuthenticated.Should().BeTrue();
        cookieStore.HasPersistedCookie.Should().BeTrue("the fresh rv_session cookie is persisted after the password change");
        bootstrapState.IsPending.Should().BeFalse();
        bootstrapState.CurrentPassword.Should().BeNull();
        sut.CurrentPassword.Should().BeEmpty();
        sut.NewPassword.Should().BeEmpty();
        sut.ConfirmPassword.Should().BeEmpty();
        navigator.LastRoute.Should().Be("home");
        sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task SignInCommand_should_park_the_challenge_and_route_to_the_two_factor_screen()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => Task.FromResult(
                new LoginClientResponse(false, true, "challenge-token-abc123", null, ["totp", "backup_code"])),
        };
        var sessionService = BuildSessionService(authApi, cookieStore);
        var navigator = new FakeNavigator();
        var challengeState = new TwoFactorChallengeState();
        var sut = new LoginViewModel(sessionService, navigator, new FakeBootstrapPasswordFlowState(), challengeState, new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
            UserName = "alex",
            Password = "password"
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        await sut.SignInCommand.ExecuteAsync(null);

        navigator.LastRoute.Should().Be("two-factor-challenge");
        navigator.TwoFactorChallengeNavigations.Should().Be(1);
        challengeState.IsPending.Should().BeTrue();
        challengeState.ChallengeToken.Should().Be("challenge-token-abc123");
        challengeState.AvailableMethods.Should().Equal("totp", "backup_code");

        sessionService.IsAuthenticated.Should().BeFalse("a challenge is not a session");
        cookieStore.PersistCalls.Should().Be(
            0, "nothing may be persisted until the second factor has actually been verified");
        sut.Password.Should().BeEmpty(
            "the password must not sit in a field behind the challenge screen, where a back gesture would reveal it");
        sut.ErrorMessage.Should().BeEmpty();
        sut.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task SignInCommand_should_refuse_a_two_factor_answer_that_carries_no_challenge_token()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => Task.FromResult(new LoginClientResponse(false, true, null, null, null)),
        };
        var sessionService = BuildSessionService(authApi);
        var navigator = new FakeNavigator();
        var challengeState = new TwoFactorChallengeState();
        var sut = new LoginViewModel(sessionService, navigator, new FakeBootstrapPasswordFlowState(), challengeState, new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
            UserName = "alex",
            Password = "password"
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        await sut.SignInCommand.ExecuteAsync(null);

        navigator.LastRoute.Should().BeNull();
        challengeState.IsPending.Should().BeFalse();
        sut.ErrorMessage.Should().Be(LoginViewModel.MissingChallengeTokenMessage);
        sessionService.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task SignInCommand_should_not_show_the_raw_binding_verifier_required_code_to_the_user()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => throw new ApiException(400, "binding_verifier_required"),
        };
        var sut = new LoginViewModel(
            BuildSessionService(authApi), new FakeNavigator(), new FakeBootstrapPasswordFlowState(), new TwoFactorChallengeState(), new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
            UserName = "alex",
            Password = "password"
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        await sut.SignInCommand.ExecuteAsync(null);

        sut.ErrorMessage.Should().Be(LoginViewModel.BindingUnavailableMessage);
        sut.ErrorMessage.Should().NotContain("binding_verifier_required");
    }

    [Fact]
    public async Task SignInCommand_should_show_the_ordinary_failure_copy_for_a_cluster_outcome()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => throw new WriteUnconfirmedException(),
        };
        var sessionService = BuildSessionService(authApi);
        var sut = new LoginViewModel(
            sessionService, new FakeNavigator(), new FakeBootstrapPasswordFlowState(), new TwoFactorChallengeState(), new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
            UserName = "alex",
            Password = "password"
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        await sut.SignInCommand.ExecuteAsync(null);

        sut.ErrorMessage.Should().Be(LoginViewModel.SignInNotCompletedMessage);
        sessionService.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task SubmitCommand_should_route_to_sign_in_when_the_password_change_is_unconfirmed()
    {
        var authApi = new FakeAuthApiClient
        {
            ChangePasswordHandler = (_, _, _) => throw new WriteUnconfirmedException(),
        };
        var sessionService = BuildSessionService(authApi);
        var navigator = new FakeNavigator();
        var bootstrapState = new FakeBootstrapPasswordFlowState();
        bootstrapState.Begin("ChangeMeNow!123");
        var sut = new ChangePasswordViewModel(sessionService, navigator, bootstrapState)
        {
            NewPassword = "AdminPass!12345",
            ConfirmPassword = "AdminPass!12345"
        };

        sut.Initialize();
        await sut.SubmitCommand.ExecuteAsync(null);

        navigator.LastRoute.Should().Be("login", "the password was changed, and no session was saved");
        bootstrapState.IsPending.Should().BeFalse();
        sut.NewPassword.Should().BeEmpty();
        sessionService.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task SignInCommand_should_still_pass_every_OTHER_api_failure_through_verbatim()
    {
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => throw new ApiException(429, "Too many attempts. Try again later."),
        };
        var sut = new LoginViewModel(
            BuildSessionService(authApi), new FakeNavigator(), new FakeBootstrapPasswordFlowState(), new TwoFactorChallengeState(), new ChallengeBinding())
        {
            ServerBaseUrl = "https://reeve.example.local/",
            UserName = "alex",
            Password = "password"
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        await sut.SignInCommand.ExecuteAsync(null);

        sut.ErrorMessage.Should().Be("Too many attempts. Try again later.");
        sut.ErrorMessage.Should().NotBe(LoginViewModel.BindingUnavailableMessage);
    }
}
