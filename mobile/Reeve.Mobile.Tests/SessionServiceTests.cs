using System.Net;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Models;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class SessionServiceTests
{
    private static SessionService BuildSut(
        FakeAuthApiClient authApi,
        FakeCookieSessionStore cookieStore,
        FakeApiConfigurationStore? configurationStore = null,
        ChallengeBinding? challengeBinding = null)
    {
        configurationStore ??= new FakeApiConfigurationStore { Value = ApiServerDefaults.DefaultBaseUrl };

        return new SessionService(authApi, configurationStore, cookieStore, challengeBinding ?? new ChallengeBinding());
    }

    [Fact]
    public async Task InitializeAsync_with_valid_persisted_cookie_lands_authenticated()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => Task.FromResult(TestData.DefaultUser),
        };
        var sut = BuildSut(authApi, cookieStore);

        await sut.InitializeAsync();

        sut.IsAuthenticated.Should().BeTrue();
        sut.CurrentUser!.UserName.Should().Be("alex");
        cookieStore.RehydrateCalls.Should().Be(1, "the persisted cookie must be loaded into the container before the probe");
        cookieStore.PersistCalls.Should().BeGreaterThan(0, "a successful probe re-persists the slid cookie expiry");
    }

    [Fact]
    public async Task Sign_out_raises_an_AUTHORITATIVE_teardown()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => Task.FromResult(TestData.DefaultUser),
        };
        var sut = BuildSut(authApi, cookieStore);
        await sut.InitializeAsync();

        var raises = new List<EventArgs>();
        sut.SessionChanged += (_, e) => raises.Add(e);

        await sut.LogoutAsync();

        raises.Should().ContainSingle().Which.Should().BeOfType<SessionChangedEventArgs>()
            .Which.IsAuthoritativeTeardown.Should().BeTrue(
                "an explicit logout purges the cookie, so it is the proven teardown the external-surface scrub " +
                "is defined for");
    }

    [Fact]
    public async Task A_401_teardown_raises_an_AUTHORITATIVE_teardown()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => throw new ApiException((int)HttpStatusCode.Unauthorized, "Unauthenticated"),
        };
        var sut = BuildSut(authApi, cookieStore);
        var raises = new List<EventArgs>();
        sut.SessionChanged += (_, e) => raises.Add(e);

        await sut.InitializeAsync();

        raises.Should().ContainSingle().Which.Should().BeOfType<SessionChangedEventArgs>()
            .Which.IsAuthoritativeTeardown.Should().BeTrue(
                "a real HTTP status proves the cookie is dead — that is the arm that purges it");
    }

    [Fact]
    public async Task SetBaseUrlAsync_with_the_address_already_in_use_raises_nothing()
    {
        var configurationStore = new FakeApiConfigurationStore { Value = "https://home.example.com" };
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => throw new HttpRequestException("connection refused"),
        };
        var sut = BuildSut(authApi, cookieStore, configurationStore);
        await sut.InitializeAsync();
        var raises = new List<EventArgs>();
        sut.SessionChanged += (_, e) => raises.Add(e);

        await sut.SetBaseUrlAsync("https://home.example.com/");

        raises.Should().BeEmpty(
            "an unchanged address changes nobody's view of the session, and the login screen re-submits it on " +
            "every appearance");
        sut.BaseUrl.Should().Be("https://home.example.com");
    }

    [Fact]
    public async Task SetBaseUrlAsync_with_a_new_address_raises_a_change_that_is_NOT_a_teardown()
    {
        var configurationStore = new FakeApiConfigurationStore { Value = "https://home.example.com" };
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => throw new HttpRequestException("connection refused"),
        };
        var sut = BuildSut(authApi, cookieStore, configurationStore);
        await sut.InitializeAsync();
        var raises = new List<EventArgs>();
        sut.SessionChanged += (_, e) => raises.Add(e);

        await sut.SetBaseUrlAsync("https://cabin.example.com");

        raises.Should().ContainSingle().Which.Should().BeOfType<SessionChangedEventArgs>()
            .Which.IsAuthoritativeTeardown.Should().BeFalse(
                "editing the address invalidates no session — the persisted cookie is untouched and may still be " +
                "recoverable, so nothing destructive may run off this");
        cookieStore.ClearCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_rehydrated_cold_start_raises_a_change_that_is_NOT_a_teardown()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => Task.FromResult(TestData.DefaultUser),
        };
        var sut = BuildSut(authApi, cookieStore);
        var raises = new List<EventArgs>();
        sut.SessionChanged += (_, e) => raises.Add(e);

        await sut.InitializeAsync();

        raises.Should().ContainSingle().Which.Should().BeOfType<SessionChangedEventArgs>()
            .Which.IsAuthoritativeTeardown.Should().BeFalse("a session appearing is the opposite of a teardown");
    }

    [Fact]
    public async Task InitializeAsync_clears_session_when_probe_returns_401()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => throw new ApiException((int)HttpStatusCode.Unauthorized, "Unauthenticated"),
        };
        var sut = BuildSut(authApi, cookieStore);

        await sut.InitializeAsync();

        sut.IsAuthenticated.Should().BeFalse();
        sut.CurrentUser.Should().BeNull();
        cookieStore.ClearCalls.Should().Be(1, "a dead cookie must be purged so it is not replayed");
    }

    [Fact]
    public async Task InitializeAsync_keeps_the_cookie_when_the_probe_answers_503()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var probes = 0;
        var answering = false;
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) =>
            {
                probes++;
                return answering
                    ? Task.FromResult(TestData.DefaultUser)
                    : throw new ApiException((int)HttpStatusCode.ServiceUnavailable, "The identity provider is unavailable");
            },
        };
        var sut = BuildSut(authApi, cookieStore);

        await sut.InitializeAsync();

        sut.IsAuthenticated.Should().BeFalse("an unverified identity must not be treated as signed in");
        sut.CurrentUser.Should().BeNull();
        cookieStore.ClearCalls.Should().Be(0, "a 503 is not proof the cookie is dead, and the purge is irreversible");

        answering = true;
        await sut.InitializeAsync();

        sut.IsAuthenticated.Should().BeTrue(
            "a 503 decides nothing, so a later probe must be able to recover the session the outage hid");
        sut.CurrentUser!.UserName.Should().Be("alex");
        probes.Should().Be(2, "the refused probe must not be latched as the process's answer");
        cookieStore.HasPersistedCookie.Should().BeTrue();
    }

    [Fact]
    public async Task InitializeAsync_does_not_strand_user_as_authenticated_when_server_unreachable()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => throw new HttpRequestException("connection refused"),
        };
        var sut = BuildSut(authApi, cookieStore);

        await sut.InitializeAsync();

        sut.IsAuthenticated.Should().BeFalse("an unverified identity must not be treated as signed in");
        cookieStore.ClearCalls.Should().Be(0, "the cookie is kept so a later successful probe can recover the session");
    }

    [Fact]
    public async Task InitializeAsync_raises_SessionChanged_when_a_rehydrated_cookie_restores_the_session()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => Task.FromResult(TestData.DefaultUser),
        };
        var sut = BuildSut(authApi, cookieStore);
        var authenticatedAtRaise = new List<bool>();
        sut.SessionChanged += (_, _) => authenticatedAtRaise.Add(sut.IsAuthenticated);

        await sut.InitializeAsync();

        authenticatedAtRaise.Should().Equal(
            [true],
            "the rehydrate must raise SessionChanged exactly once, and the subscribers must observe the session " +
            "as already authenticated when it does");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitializeAsync_never_announces_a_session_the_probe_did_not_establish(bool authoritative)
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = authoritative
                ? (_, _) => throw new ApiException((int)HttpStatusCode.Unauthorized, "Unauthenticated")
                : (_, _) => throw new HttpRequestException("connection refused"),
        };
        var sut = BuildSut(authApi, cookieStore);
        var authenticatedAtRaise = new List<bool>();
        sut.SessionChanged += (_, _) => authenticatedAtRaise.Add(sut.IsAuthenticated);

        await sut.InitializeAsync();

        authenticatedAtRaise.Should().NotContain(
            true,
            "a failed probe leaves no session, so no subscriber may ever be told the app is signed in");
    }

    public static IEnumerable<object[]> NonAuthoritativeProbeFailures()
    {
        yield return [new System.Text.Json.JsonException("unexpected '<'")];
        yield return [new NotSupportedException("no media type")];
        yield return [new TaskCanceledException("timed out")];
    }

    [Theory]
    [MemberData(nameof(NonAuthoritativeProbeFailures))]
    public async Task InitializeAsync_fails_closed_without_clearing_cookie_when_the_probe_faults_non_authoritatively(Exception probeFault)
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => throw probeFault,
        };
        var sut = BuildSut(authApi, cookieStore);

        var act = () => sut.InitializeAsync();

        await act.Should().NotThrowAsync("a probe fault must never crash the app's cold start");
        sut.IsAuthenticated.Should().BeFalse("an unverified identity must not be treated as signed in");
        sut.CurrentUser.Should().BeNull();
        cookieStore.ClearCalls.Should().Be(0, "a non-authoritative failure is not proof the cookie is dead");
    }

    [Fact]
    public async Task InitializeAsync_propagates_genuine_caller_cancellation()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, ct) => throw new OperationCanceledException(ct),
        };
        var sut = BuildSut(authApi, cookieStore);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => sut.InitializeAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task InitializeAsync_retries_after_an_offline_probe_so_a_live_cookie_still_recovers_the_session()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var offline = true;
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => offline
                ? throw new HttpRequestException("no network")
                : Task.FromResult(TestData.DefaultUser),
        };
        var sut = BuildSut(authApi, cookieStore);

        await sut.InitializeAsync();
        sut.IsAuthenticated.Should().BeFalse("an unverified identity must not be treated as signed in");

        offline = false;
        await sut.InitializeAsync();

        sut.IsAuthenticated.Should().BeTrue(
            "a non-authoritative failure decides nothing, so the latch must not have stuck — otherwise the "
            + "second call returns instantly and the app shows login to a signed-in user for the life of the "
            + "process");
        sut.CurrentUser!.UserName.Should().Be("alex");
    }

    [Fact]
    public async Task InitializeAsync_retries_after_a_cancelled_offline_probe_and_recovers_the_session()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var offline = true;
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => offline
                ? throw new HttpRequestException("no network")
                : Task.FromResult(TestData.DefaultUser),
        };
        var sut = BuildSut(authApi, cookieStore);
        using var expired = new CancellationTokenSource();
        expired.Cancel();

        var act = () => sut.InitializeAsync(expired.Token);
        await act.Should().ThrowAsync<OperationCanceledException>(
            "the caller's own bound must still be honoured — a widget that blows its goAsync budget is an ANR");

        offline = false;
        await sut.InitializeAsync();

        sut.IsAuthenticated.Should().BeTrue(
            "a cancelled wait over an offline probe is not an answer about the session, so the next caller must "
            + "re-probe and recover it — a latch that swallowed both would pin the process to 'signed out'");
    }

    [Fact]
    public async Task InitializeAsync_shares_one_probe_and_one_callers_deadline_cannot_cancel_it_for_the_others()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var probes = 0;
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = async (_, token) =>
            {
                Interlocked.Increment(ref probes);
                started.TrySetResult();
                await release.Task;
                token.IsCancellationRequested.Should().BeFalse(
                    "the shared probe must not be cancellable by any single caller's token");
                return TestData.DefaultUser;
            },
        };
        var sut = BuildSut(authApi, cookieStore);
        using var widgetDeadline = new CancellationTokenSource();

        var widget = sut.InitializeAsync(widgetDeadline.Token);
        var app = sut.InitializeAsync();
        await started.Task;

        widgetDeadline.Cancel();
        var act = () => widget;
        await act.Should().ThrowAsync<OperationCanceledException>();

        release.SetResult();
        await app;

        probes.Should().Be(1, "concurrent callers must share one probe, not each open their own /me round trip");
        sut.IsAuthenticated.Should().BeTrue(
            "the caller that did NOT time out must still get its session — the widget's deadline is not the "
            + "app's");
    }

    [Fact]
    public async Task InitializeAsync_does_not_re_probe_once_an_authoritative_answer_has_landed()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var probes = 0;
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) =>
            {
                probes++;
                throw new ApiException((int)HttpStatusCode.Unauthorized, "Unauthenticated");
            },
        };
        var sut = BuildSut(authApi, cookieStore);

        await sut.InitializeAsync();
        await sut.InitializeAsync();

        probes.Should().Be(1, "an authoritative HTTP status settles the question for the process");
    }

    [Fact]
    public async Task InitializeAsync_never_demotes_a_session_established_since_the_last_failed_probe()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var offline = true;
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => offline
                ? throw new HttpRequestException("no network")
                : Task.FromResult(TestData.DefaultUser),
        };
        var sut = BuildSut(authApi, cookieStore);

        await sut.InitializeAsync();
        await sut.LoginAsync("alex", "password");
        sut.IsAuthenticated.Should().BeTrue();

        await sut.InitializeAsync();

        sut.IsAuthenticated.Should().BeTrue(
            "a transport failure says nothing about a session the user just established by hand");
        cookieStore.ClearCalls.Should().Be(0, "and nothing authoritative happened, so the cookie stands");
    }

    private static async Task<(SessionService Sut, FakeCookieSessionStore CookieStore, List<bool> AuthenticatedAtRaise, Task Probe, Action ReleaseProbe)> StartParkedProbeAsync(
        Func<Reeve.Contracts.CurrentUserResponse> probeOutcome,
        Reeve.Contracts.CurrentUserResponse loginUser)
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = async (_, _) =>
            {
                probeEntered.TrySetResult();
                await releaseProbe.Task;
                return probeOutcome();
            },
            LoginHandler = (_, _, _) => Task.FromResult(new Reeve.Contracts.LoginClientResponse(false, false, null, loginUser, null)),
        };
        var sut = BuildSut(authApi, cookieStore);
        var authenticatedAtRaise = new List<bool>();
        sut.SessionChanged += (_, _) => authenticatedAtRaise.Add(sut.IsAuthenticated);

        var probe = sut.InitializeAsync();
        await probeEntered.Task;
        return (sut, cookieStore, authenticatedAtRaise, probe, () => releaseProbe.SetResult());
    }

    [Fact]
    public async Task InitializeAsync_401_does_not_tear_down_a_session_signed_in_while_the_probe_was_on_the_wire()
    {
        var userB = new Reeve.Contracts.CurrentUserResponse(
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            "blake",
            "Blake",
            "blake@example.com",
            false,
            ["Member"],
            ["devices.view"]);
        var (sut, cookieStore, authenticatedAtRaise, probe, releaseProbe) = await StartParkedProbeAsync(
            () => throw new ApiException((int)HttpStatusCode.Unauthorized, "Unauthenticated"),
            userB);

        await sut.LoginAsync("blake", "password");
        var persistsAfterLogin = cookieStore.PersistCalls;

        releaseProbe();
        await probe;

        sut.IsAuthenticated.Should().BeTrue(
            "the 401 is about the cookie the probe started with, not the one the login has since persisted");
        sut.CurrentUser!.UserName.Should().Be("blake");
        cookieStore.ClearCalls.Should().Be(
            0,
            "purging here would delete the cookie the login just wrote and leave the session unrecoverable");
        cookieStore.HasPersistedCookie.Should().BeTrue();
        cookieStore.PersistCalls.Should().Be(persistsAfterLogin, "the stale probe must not write anything back");
        authenticatedAtRaise.Should().Equal(
            [true],
            "only the sign-in is a real transition — no sign-out scrub may be fanned out behind it");
    }

    [Fact]
    public async Task InitializeAsync_success_does_not_resurrect_a_session_signed_out_while_the_probe_was_on_the_wire()
    {
        var (sut, cookieStore, authenticatedAtRaise, probe, releaseProbe) = await StartParkedProbeAsync(
            () => TestData.DefaultUser,
            TestData.DefaultUser);

        await sut.LoginAsync("alex", "password");
        await sut.LogoutAsync();
        sut.IsAuthenticated.Should().BeFalse();

        releaseProbe();
        await probe;

        sut.IsAuthenticated.Should().BeFalse(
            "a sign-out that landed after the probe started is the authoritative answer, not the stale 200");
        sut.CurrentUser.Should().BeNull();
        cookieStore.HasPersistedCookie.Should().BeFalse("the stale 200 must not re-persist a purged cookie");
        authenticatedAtRaise.Should().Equal(
            [true, false],
            "exactly the sign-in and the sign-out — the stale probe adds no transition of its own");
    }

    [Fact]
    public async Task LoginAsync_persists_the_session_cookie_and_records_the_user_on_success()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => Task.FromResult(new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null)),
        };
        var sut = BuildSut(authApi, cookieStore);

        var response = await sut.LoginAsync("alex", "password");

        response.User.Should().NotBeNull();
        sut.IsAuthenticated.Should().BeTrue();
        sut.CurrentUser!.UserName.Should().Be("alex");
        cookieStore.HasPersistedCookie.Should().BeTrue();
        cookieStore.PersistCalls.Should().Be(1);
    }

    [Fact]
    public async Task LoginAsync_does_not_authenticate_when_password_change_is_required()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => Task.FromResult(new Reeve.Contracts.LoginClientResponse(true, false, null, null, null)),
        };
        var sut = BuildSut(authApi, cookieStore);

        var response = await sut.LoginAsync("admin", "ChangeMeNow!123");

        response.RequiresPasswordChange.Should().BeTrue();
        sut.IsAuthenticated.Should().BeFalse("the session cookie is not issued until the password is changed");
        cookieStore.PersistCalls.Should().Be(0);
    }

    [Fact]
    public async Task VerifyTwoFactorAsync_persists_the_session_cookie_and_records_the_user_on_success()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            VerifyTwoFactorHandler = (_, _, _) => Task.FromResult(
                new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null)),
        };
        var sut = BuildSut(authApi, cookieStore);
        var raises = new List<EventArgs>();
        sut.SessionChanged += (_, e) => raises.Add(e);

        var response = await sut.VerifyTwoFactorAsync("challenge-token-abc123", "123456", backupCode: null);

        response.User.Should().NotBeNull();
        sut.IsAuthenticated.Should().BeTrue();
        sut.CurrentUser!.UserName.Should().Be("alex");
        cookieStore.HasPersistedCookie.Should().BeTrue(
            "the verified response carried Set-Cookie: rv_session, and a session that is not persisted does not "
            + "survive the next cold start");
        cookieStore.PersistCalls.Should().Be(1);
        raises.Should().ContainSingle().Which.Should().BeOfType<SessionChangedEventArgs>()
            .Which.IsAuthoritativeTeardown.Should().BeFalse(
                "a session APPEARING is never a teardown — flagging it would fan the destructive "
                + "external-surface scrub out behind a successful sign-in");
    }

    [Fact]
    public async Task VerifyTwoFactorAsync_sends_the_parked_challenge_token_and_the_code_it_was_given()
    {
        Reeve.Contracts.TotpLoginVerifyRequest? sent = null;
        var authApi = new FakeAuthApiClient
        {
            VerifyTwoFactorHandler = (_, request, _) =>
            {
                sent = request;
                return Task.FromResult(new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null));
            },
        };
        var binding = new ChallengeBinding();
        var minted = binding.Mint();
        var sut = BuildSut(authApi, new FakeCookieSessionStore(), challengeBinding: binding);

        await sut.VerifyTwoFactorAsync("challenge-token-abc123", totp: null, backupCode: "ABCDE-FGHIJ");

        sent!.ChallengeToken.Should().Be("challenge-token-abc123");
        sent.BackupCode.Should().Be("ABCDE-FGHIJ");
        sent.Totp.Should().BeNull("only one factor is offered per attempt; sending both would be ambiguous");
        sent.BindingVerifier.Should().Be(
            minted,
            "the raw verifier the login minted is what proves this client caused the challenge to exist. "
            + "It is read from the binding's own memory rather than taken as a parameter, so no caller — an "
            + "intent handler, a deep link, a future OIDC handoff — can hand this method one it did not mint");
    }

    [Fact]
    public async Task VerifyTwoFactorAsync_does_not_authenticate_when_the_answer_carries_no_user()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            VerifyTwoFactorHandler = (_, _, _) => Task.FromResult(
                new Reeve.Contracts.LoginClientResponse(false, true, "another-challenge", null, ["totp"])),
        };
        var sut = BuildSut(authApi, cookieStore);

        await sut.VerifyTwoFactorAsync("challenge-token-abc123", "123456", backupCode: null);

        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.PersistCalls.Should().Be(0);
    }

    [Fact]
    public async Task VerifyTwoFactorAsync_leaves_everything_untouched_when_the_server_rejects_the_code()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            VerifyTwoFactorHandler = (_, _, _) => throw new ApiException((int)HttpStatusCode.Unauthorized, "wrong_code"),
        };
        var sut = BuildSut(authApi, cookieStore);
        var raises = new List<EventArgs>();
        sut.SessionChanged += (_, e) => raises.Add(e);

        var act = () => sut.VerifyTwoFactorAsync("challenge-token-abc123", "000000", backupCode: null);

        (await act.Should().ThrowAsync<ApiException>()).Which.Message.Should().Be("wrong_code");
        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.PersistCalls.Should().Be(0);
        cookieStore.ClearCalls.Should().Be(0);
        raises.Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyTwoFactorAsync_401_probe_does_not_tear_down_a_session_the_second_factor_just_established()
    {
        var cookieStore = new FakeCookieSessionStore { HasStoredCookie = true };
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = async (_, _) =>
            {
                probeEntered.TrySetResult();
                await releaseProbe.Task;
                throw new ApiException((int)HttpStatusCode.Unauthorized, "Unauthenticated");
            },
            VerifyTwoFactorHandler = (_, _, _) => Task.FromResult(
                new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null)),
        };
        var sut = BuildSut(authApi, cookieStore);
        var authenticatedAtRaise = new List<bool>();
        sut.SessionChanged += (_, _) => authenticatedAtRaise.Add(sut.IsAuthenticated);

        var probe = sut.InitializeAsync();
        await probeEntered.Task;

        await sut.VerifyTwoFactorAsync("challenge-token-abc123", "123456", backupCode: null);
        var persistsAfterVerify = cookieStore.PersistCalls;

        releaseProbe.SetResult();
        await probe;

        sut.IsAuthenticated.Should().BeTrue(
            "the 401 is about the cookie the probe started with, not the one the second factor has since persisted");
        cookieStore.ClearCalls.Should().Be(0);
        cookieStore.HasPersistedCookie.Should().BeTrue();
        cookieStore.PersistCalls.Should().Be(persistsAfterVerify, "the stale probe must not write anything back");
        authenticatedAtRaise.Should().Equal(
            [true],
            "only the 2FA sign-in is a real transition — no sign-out scrub may be fanned out behind it");
    }

    private static FakeAuthApiClient BindingEnforcingAuthApi()
    {
        var commitments = new Dictionary<string, string>(StringComparer.Ordinal);
        var issued = 0;

        return new FakeAuthApiClient
        {
            LoginHandler = (_, request, _) =>
            {
                if (string.IsNullOrWhiteSpace(request.BindingVerifier))
                {
                    throw new ApiException(400, "binding_verifier_required");
                }

                var token = $"challenge-token-{++issued}";
                commitments[token] = request.BindingVerifier;
                return Task.FromResult(new Reeve.Contracts.LoginClientResponse(
                    false, true, token, null, ["totp", "backup_code"]));
            },
            VerifyTwoFactorHandler = (_, request, _) =>
            {
                if (string.IsNullOrEmpty(request.BindingVerifier)
                    || !commitments.TryGetValue(request.ChallengeToken, out var expected)
                    || !string.Equals(request.BindingVerifier, expected, StringComparison.Ordinal))
                {
                    throw new ApiException(401, "challenge_expired");
                }

                return Task.FromResult(new Reeve.Contracts.LoginClientResponse(
                    false, false, null, TestData.DefaultUser, null));
            },
        };
    }

    [Fact]
    public async Task A_second_factor_cannot_be_completed_without_the_binding_verifier_the_login_minted()
    {
        var authApi = BindingEnforcingAuthApi();
        var binding = new ChallengeBinding();
        var cookieStore = new FakeCookieSessionStore();
        var sut = BuildSut(authApi, cookieStore, challengeBinding: binding);

        var login = await sut.LoginAsync("alex", "password");

        login.Requires2Fa.Should().BeTrue();
        login.User.Should().BeNull("a challenge is not a session");
        binding.Verifier.Should().MatchRegex(
            "^[A-Za-z0-9_-]{43}$",
            "the login must have minted before it asked — the response it is holding already carries the "
            + "challenge, so there is no later moment at which that challenge could be bound");

        var verified = await sut.VerifyTwoFactorAsync(login.ChallengeToken!, "123456", backupCode: null);

        verified.User.Should().NotBeNull();
        sut.IsAuthenticated.Should().BeTrue();
        cookieStore.HasPersistedCookie.Should().BeTrue();
        binding.Verifier.Should().BeNull(
            "the challenge is spent, so its verifier is worth nothing and must not be left lying in memory for "
            + "the rest of the process");
    }

    [Fact]
    public async Task A_verifier_from_a_different_sign_in_attempt_is_refused_rather_than_accepted()
    {
        var authApi = BindingEnforcingAuthApi();
        var binding = new ChallengeBinding();
        var cookieStore = new FakeCookieSessionStore();
        var sut = BuildSut(authApi, cookieStore, challengeBinding: binding);

        var plantedChallenge = (await sut.LoginAsync("mallory", "password")).ChallengeToken!;
        await sut.LoginAsync("alex", "password");

        var act = () => sut.VerifyTwoFactorAsync(plantedChallenge, "123456", backupCode: null);

        (await act.Should().ThrowAsync<ApiException>()).Which.Message.Should().Be(
            "challenge_expired",
            "the wire detail is identical for a missing binding, a mismatched one and a genuinely expired "
            + "challenge — the cause is in the server's audit as binding_mismatch, never in the response");
        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.PersistCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_login_that_was_never_owed_a_second_factor_does_not_leave_its_verifier_behind()
    {
        var binding = new ChallengeBinding();
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => Task.FromResult(
                new Reeve.Contracts.LoginClientResponse(false, false, null, TestData.DefaultUser, null)),
        };
        var sut = BuildSut(authApi, new FakeCookieSessionStore(), challengeBinding: binding);

        await sut.LoginAsync("alex", "password");

        sut.IsAuthenticated.Should().BeTrue("the arrangement is an ordinary sign-in, not a failure");
        binding.Verifier.Should().BeNull(
            "no challenge was issued, so nothing was ever bound to that verifier and there is nothing left for "
            + "it to authorise — a bearer credential kept for no reason is a bearer credential kept for no "
            + "reason");
    }

    [Fact]
    public async Task A_bootstrap_password_change_login_does_not_leave_its_verifier_behind_either()
    {
        var binding = new ChallengeBinding();
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => Task.FromResult(
                new Reeve.Contracts.LoginClientResponse(true, false, null, null, null)),
        };
        var sut = BuildSut(authApi, new FakeCookieSessionStore(), challengeBinding: binding);

        await sut.LoginAsync("alex", "password");

        binding.Verifier.Should().BeNull("a rotation is not a challenge, and nothing here can redeem one");
    }

    [Fact]
    public async Task A_login_that_never_reached_the_server_does_not_leave_its_verifier_behind_either()
    {
        var binding = new ChallengeBinding();
        var authApi = new FakeAuthApiClient
        {
            LoginHandler = (_, _, _) => throw new ApiException(401, "Invalid credentials"),
        };
        var sut = BuildSut(authApi, new FakeCookieSessionStore(), challengeBinding: binding);

        var act = () => sut.LoginAsync("alex", "wrong");

        await act.Should().ThrowAsync<ApiException>("the failure itself must still reach the login screen");
        binding.Verifier.Should().BeNull("a login that failed bound nothing");
    }

    [Fact]
    public async Task A_login_that_IS_owed_a_second_factor_keeps_the_verifier_that_challenge_needs()
    {
        var binding = new ChallengeBinding();
        var authApi = BindingEnforcingAuthApi();
        var sut = BuildSut(authApi, new FakeCookieSessionStore(), challengeBinding: binding);

        var login = await sut.LoginAsync("alex", "password");

        login.Requires2Fa.Should().BeTrue();
        binding.Verifier.Should().MatchRegex(
            "^[A-Za-z0-9_-]{43}$",
            "this login DID issue a challenge, and the verifier is the only thing that can redeem it");

        var verified = await sut.VerifyTwoFactorAsync(login.ChallengeToken!, "123456", backupCode: null);

        verified.User.Should().NotBeNull("and the verify still succeeds end to end");
    }

    [Fact]
    public async Task A_background_401_does_not_discard_the_verifier_of_a_challenge_still_in_progress()
    {
        var authApi = BindingEnforcingAuthApi();
        var binding = new ChallengeBinding();
        var sut = BuildSut(authApi, new FakeCookieSessionStore(), challengeBinding: binding);

        var login = await sut.LoginAsync("alex", "password");
        var minted = binding.Verifier;

        await sut.NotifyUnauthorizedAsync();

        binding.Verifier.Should().Be(minted, "the 401 was about a session this challenge was never part of");

        var verified = await sut.VerifyTwoFactorAsync(login.ChallengeToken!, "123456", backupCode: null);

        verified.User.Should().NotBeNull("the challenge was still good, and so was the verifier bound to it");
        sut.IsAuthenticated.Should().BeTrue();
    }

    [Fact]
    public async Task SetBaseUrlAsync_should_normalize_and_persist_the_updated_base_url()
    {
        var cookieStore = new FakeCookieSessionStore();
        var configurationStore = new FakeApiConfigurationStore { Value = ApiServerDefaults.DefaultBaseUrl };
        var sut = BuildSut(new FakeAuthApiClient(), cookieStore, configurationStore);

        await sut.SetBaseUrlAsync(" https://reeve.example.local/ ");

        sut.BaseUrl.Should().Be("https://reeve.example.local");
        configurationStore.Value.Should().Be("https://reeve.example.local");
    }

    [Theory]
    [InlineData("http://")]
    [InlineData("ht!tp://x")]
    [InlineData("not-a-url")]
    [InlineData("ftp://server:21")]
    [InlineData("   ")]
    public async Task SetBaseUrlAsync_rejects_a_malformed_server_url(string malformed)
    {
        var configurationStore = new FakeApiConfigurationStore { Value = ApiServerDefaults.DefaultBaseUrl };
        var sut = BuildSut(new FakeAuthApiClient(), new FakeCookieSessionStore(), configurationStore);

        var act = () => sut.SetBaseUrlAsync(malformed);

        await act.Should().ThrowAsync<ArgumentException>();
        configurationStore.Value.Should().Be(ApiServerDefaults.DefaultBaseUrl, "the bad value must not be persisted");
    }

    [Fact]
    public async Task SetBaseUrlAsync_rejection_message_does_not_leak_the_parameter_name()
    {
        var sut = BuildSut(new FakeAuthApiClient(), new FakeCookieSessionStore());

        var act = () => sut.SetBaseUrlAsync("not-a-url");

        var assertion = await act.Should().ThrowAsync<ArgumentException>();
        assertion.Which.Message.Should().NotContain("Parameter");
        assertion.Which.Message.Should().NotContain("baseUrl");
    }

    [Fact]
    public async Task InitializeAsync_falls_back_to_the_default_when_the_persisted_base_url_is_malformed()
    {
        var configurationStore = new FakeApiConfigurationStore { Value = "ht!tp://x" };
        var authApi = new FakeAuthApiClient
        {
            CurrentUserHandler = (_, _) => throw new ApiException((int)HttpStatusCode.Unauthorized, "no session"),
        };
        var sut = BuildSut(authApi, new FakeCookieSessionStore(), configurationStore);

        var act = () => sut.InitializeAsync();

        await act.Should().NotThrowAsync();
        sut.BaseUrl.Should().Be(ApiServerDefaults.DefaultBaseUrl);
    }

    [Fact]
    public async Task LogoutAsync_clears_the_cookie_and_user()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient();
        var sut = BuildSut(authApi, cookieStore);
        await sut.LoginAsync("alex", "password");
        sut.IsAuthenticated.Should().BeTrue();

        await sut.LogoutAsync();

        sut.IsAuthenticated.Should().BeFalse();
        sut.CurrentUser.Should().BeNull();
        cookieStore.HasPersistedCookie.Should().BeFalse();
        cookieStore.ClearCalls.Should().Be(1);
    }

    [Fact]
    public async Task LogoutAsync_also_purges_the_session_copy_held_by_the_platform_WebView()
    {
        var cookieStore = new FakeCookieSessionStore();
        var bridge = new FakeWebViewSessionBridge();
        var sut = new SessionService(new FakeAuthApiClient(),
            new FakeApiConfigurationStore { Value = ApiServerDefaults.DefaultBaseUrl }, cookieStore, new ChallengeBinding(),
            oidcAuthenticator: null, webViewSessionBridge: bridge);
        await sut.LoginAsync("alex", "password");

        await sut.LogoutAsync();

        bridge.Cleared.Should().ContainSingle().Which.Should().Be(sut.BaseUrl);
    }

    [Fact]
    public async Task LogoutAsync_clears_locally_even_when_the_backend_reports_unauthorized()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            LogoutHandler = (_, _) => throw new ApiException((int)HttpStatusCode.Unauthorized, "expired"),
        };
        var sut = BuildSut(authApi, cookieStore);
        await sut.LoginAsync("alex", "password");

        await sut.LogoutAsync();

        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.HasPersistedCookie.Should().BeFalse();
    }

    [Fact]
    public async Task LogoutAsync_clears_locally_and_does_not_throw_on_a_non401_server_error()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            LogoutHandler = (_, _) => throw new ApiException((int)HttpStatusCode.InternalServerError, "boom"),
        };
        var sut = BuildSut(authApi, cookieStore);
        await sut.LoginAsync("alex", "password");

        var act = () => sut.LogoutAsync();

        await act.Should().NotThrowAsync();
        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.HasPersistedCookie.Should().BeFalse();
        cookieStore.ClearCalls.Should().Be(1, "a best-effort server logout failure must still clear the local session");
    }

    [Fact]
    public async Task LogoutAsync_clears_locally_and_does_not_throw_when_the_request_times_out()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient
        {
            LogoutHandler = (_, _) => throw new TaskCanceledException("request timed out"),
        };
        var sut = BuildSut(authApi, cookieStore);
        await sut.LoginAsync("alex", "password");

        var act = () => sut.LogoutAsync();

        await act.Should().NotThrowAsync();
        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.ClearCalls.Should().Be(1);
    }

    [Fact]
    public async Task LogoutAsync_honours_genuine_caller_cancellation_and_leaves_the_session_intact()
    {
        var cookieStore = new FakeCookieSessionStore();
        using var cts = new CancellationTokenSource();
        var authApi = new FakeAuthApiClient
        {
            LogoutHandler = (_, _) => throw new OperationCanceledException(cts.Token),
        };
        var sut = BuildSut(authApi, cookieStore);
        await sut.LoginAsync("alex", "password");
        await cts.CancelAsync();

        var act = () => sut.LogoutAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        sut.IsAuthenticated.Should().BeTrue("genuine cancellation leaves the session intact for a retry");
    }

    [Fact]
    public async Task LogoutAsync_does_not_crash_when_purging_the_persisted_cookie_faults()
    {
        var cookieStore = new FakeCookieSessionStore { ClearFault = () => new InvalidOperationException("keystore fault") };
        var sut = BuildSut(new FakeAuthApiClient(), cookieStore);
        await sut.LoginAsync("alex", "password");

        var act = () => sut.LogoutAsync();

        await act.Should().NotThrowAsync();
        sut.IsAuthenticated.Should().BeFalse("the in-memory session is dropped even if the cookie purge fails");
    }

    [Fact]
    public async Task NotifyUnauthorizedAsync_clears_the_session()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient();
        var sut = BuildSut(authApi, cookieStore);
        await sut.LoginAsync("alex", "password");
        sut.IsAuthenticated.Should().BeTrue();

        await ((Reeve.Mobile.Core.Abstractions.ISessionManager)sut).NotifyUnauthorizedAsync();

        sut.IsAuthenticated.Should().BeFalse();
        sut.CurrentUser.Should().BeNull();
        cookieStore.ClearCalls.Should().Be(1);
    }

    private const string NativeCallbackUri = "dev.reeve-iot.mobile://auth-callback";

    private static SessionService BuildOidcSut(
        FakeAuthApiClient authApi,
        FakeCookieSessionStore cookieStore,
        FakeOidcAuthenticator authenticator,
        ChallengeBinding? challengeBinding = null)
    {
        return new SessionService(
            authApi,
            new FakeApiConfigurationStore { Value = ApiServerDefaults.DefaultBaseUrl },
            cookieStore,
            challengeBinding ?? new ChallengeBinding(),
            authenticator);
    }

    [Fact]
    public async Task SignInWithOidcAsync_redeems_the_handoff_with_the_verifier_it_committed_to()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient();
        OidcNativeExchangeRequest? exchanged = null;
        authApi.NativeExchangeHandler = (_, request, _) =>
        {
            exchanged = request;
            return Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };
        var authenticator = new FakeOidcAuthenticator
        {
            CallbackUri = new Uri($"{NativeCallbackUri}?handoff=handoff-token-abc"),
        };
        var sut = BuildOidcSut(authApi, cookieStore, authenticator);

        var response = await sut.SignInWithOidcAsync(Guid.Parse("33333333-3333-3333-3333-333333333333"));

        response.User.Should().NotBeNull();
        sut.IsAuthenticated.Should().BeTrue();
        cookieStore.PersistCalls.Should().BeGreaterThan(0,
            "a native sign-in must persist the rv_session cookie exactly like a local one, or the next " +
            "cold start bounces the user back to login");

        exchanged.Should().NotBeNull();
        exchanged!.Handoff.Should().Be("handoff-token-abc");

        var sentChallenge = ExtractQueryParameter(authenticator.LastStartUri!.ToString(), "bindingChallenge");
        OidcBindingChallenge.Compute(exchanged.BindingVerifier).Should().Be(sentChallenge,
            "the verifier redeemed at /native-exchange must be the pre-image of the challenge sent to " +
            "/oidc/start — that binding is the only thing that makes an intercepted hand-off useless");
    }

    [Fact]
    public async Task SignInWithOidcAsync_opens_the_native_start_endpoint_at_the_configured_server()
    {
        var authenticator = new FakeOidcAuthenticator
        {
            CallbackUri = new Uri($"{NativeCallbackUri}?handoff=handoff-token-abc"),
        };
        var sut = BuildOidcSut(new FakeAuthApiClient(), new FakeCookieSessionStore(), authenticator);
        await sut.SetBaseUrlAsync("https://home.example.com");

        await sut.SignInWithOidcAsync(Guid.Parse("33333333-3333-3333-3333-333333333333"));

        var start = authenticator.LastStartUri!.ToString();
        start.Should().StartWith("https://home.example.com/api/auth/oidc/start?",
            "the browser must be sent to the server the user configured, not to a compiled-in default");
        ExtractQueryParameter(start, "client").Should().Be("native",
            "an un-flagged request is rejected by the backend on purpose");
        ExtractQueryParameter(start, "providerId").Should().Be("33333333-3333-3333-3333-333333333333");
    }

    [Fact]
    public async Task SignInWithOidcAsync_returns_the_2fa_challenge_without_creating_a_session()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authApi = new FakeAuthApiClient();
        OidcNativeExchangeRequest? exchanged = null;
        authApi.NativeExchangeHandler = (_, request, _) =>
        {
            exchanged = request;
            return Task.FromResult(new LoginClientResponse(
                false, true, "challenge-abc", null, ["totp", "backup_code"]));
        };
        var authenticator = new FakeOidcAuthenticator
        {
            CallbackUri = new Uri($"{NativeCallbackUri}?handoff=handoff-token-abc"),
        };
        var sut = BuildOidcSut(authApi, cookieStore, authenticator);

        var response = await sut.SignInWithOidcAsync(Guid.NewGuid());

        response.Requires2Fa.Should().BeTrue();
        response.ChallengeToken.Should().Be("challenge-abc");
        response.AvailableMethods.Should().BeEquivalentTo(["totp", "backup_code"],
            "the methods reach the app in the exchange body, so it can pick its screen without " +
            "another call and without them ever riding in an Android intent");
        response.User.Should().BeNull();

        exchanged.Should().NotBeNull(
            "the hand-off is redeemed on EVERY path — the second factor is discovered by redeeming " +
            "it, not by reading the redirect");
        exchanged!.Handoff.Should().Be("handoff-token-abc");
        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.PersistCalls.Should().Be(0,
            "no session may exist — partial or otherwise — while a second factor is still owed");
    }

    [Fact]
    public async Task SignInWithOidcAsync_leaves_the_verifier_where_the_second_factor_can_spend_it()
    {
        var authApi = new FakeAuthApiClient();
        TotpLoginVerifyRequest? verified = null;
        authApi.NativeExchangeHandler = (_, _, _) => Task.FromResult(
            new LoginClientResponse(false, true, "challenge-abc", null, ["totp"]));
        authApi.VerifyTwoFactorHandler = (_, request, _) =>
        {
            verified = request;
            return Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };
        var authenticator = new FakeOidcAuthenticator
        {
            CallbackUri = new Uri($"{NativeCallbackUri}?handoff=handoff-token-abc"),
        };
        var sut = BuildOidcSut(authApi, new FakeCookieSessionStore(), authenticator);

        await sut.SignInWithOidcAsync(Guid.NewGuid());

        await sut.VerifyTwoFactorAsync("challenge-abc", "123456", backupCode: null);

        var sentChallenge = ExtractQueryParameter(authenticator.LastStartUri!.ToString(), "bindingChallenge");
        verified.Should().NotBeNull();
        OidcBindingChallenge.Compute(verified!.BindingVerifier!).Should().Be(sentChallenge,
            "the challenge was minted against the commitment sent to /oidc/start; presenting any " +
            "other value — or none — is a 401 for every enrolled native OIDC user");
    }

    [Fact]
    public async Task SignInWithOidcAsync_drops_the_verifier_when_no_second_factor_was_owed()
    {
        var binding = new ChallengeBinding();
        var authenticator = new FakeOidcAuthenticator
        {
            CallbackUri = new Uri($"{NativeCallbackUri}?handoff=handoff-token-abc"),
        };
        var sut = BuildOidcSut(new FakeAuthApiClient(), new FakeCookieSessionStore(), authenticator, binding);

        await sut.SignInWithOidcAsync(Guid.NewGuid());

        binding.Verifier.Should().BeNull(
            "the exchange answered with a user and no challenge, so this verifier now has authority " +
            "over nothing and must not outlive the sign-in that minted it");
    }

    [Fact]
    public async Task SignInWithOidcAsync_reports_an_identity_provider_error_and_leaves_no_session()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authenticator = new FakeOidcAuthenticator
        {
            CallbackUri = new Uri($"{NativeCallbackUri}?error=access_denied"),
        };
        var sut = BuildOidcSut(new FakeAuthApiClient(), cookieStore, authenticator);

        var act = async () => await sut.SignInWithOidcAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<ApiException>();
        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.PersistCalls.Should().Be(0);
    }

    [Fact]
    public async Task SignInWithOidcAsync_reports_a_callback_that_carries_nothing_usable()
    {
        var authenticator = new FakeOidcAuthenticator
        {
            CallbackUri = new Uri($"{NativeCallbackUri}?nothing=here"),
        };
        var sut = BuildOidcSut(new FakeAuthApiClient(), new FakeCookieSessionStore(), authenticator);

        var act = async () => await sut.SignInWithOidcAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<ApiException>(
            "a callback with neither a hand-off nor a challenge is a broken deployment, not a silent no-op");
    }

    [Fact]
    public async Task SignInWithOidcAsync_propagates_the_users_cancellation_in_the_browser()
    {
        var cookieStore = new FakeCookieSessionStore();
        var authenticator = new FakeOidcAuthenticator
        {
            Fault = () => new TaskCanceledException("The user cancelled."),
        };
        var sut = BuildOidcSut(new FakeAuthApiClient(), cookieStore, authenticator);

        var act = async () => await sut.SignInWithOidcAsync(Guid.NewGuid());

        await act.Should().ThrowAsync<OperationCanceledException>(
            "backing out of the system browser is a cancellation, and the view model renders that " +
            "differently from a fault so the user is not told something broke");
        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.PersistCalls.Should().Be(0);
    }

    [Fact]
    public async Task SignInWithOidcAsync_never_puts_the_verifier_anywhere_but_the_exchange_body()
    {
        var authApi = new FakeAuthApiClient();
        var exchanged = new List<OidcNativeExchangeRequest>();
        authApi.NativeExchangeHandler = (_, request, _) =>
        {
            exchanged.Add(request);
            return Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };
        var cookieStore = new FakeCookieSessionStore();
        var authenticator = new FakeOidcAuthenticator
        {
            CallbackUri = new Uri($"{NativeCallbackUri}?handoff=handoff-token-abc"),
        };
        var sut = BuildOidcSut(authApi, cookieStore, authenticator);

        await sut.SignInWithOidcAsync(Guid.NewGuid());
        var verifier = exchanged.Single().BindingVerifier;
        verifier.Should().NotBeNullOrWhiteSpace();

        authenticator.LastStartUri!.ToString().Should().NotContain(verifier,
            "only the S256 COMMITMENT may be opened in the system browser; sending the pre-image " +
            "would put it in a URL the browser keeps in history and every custom-tab provider sees, " +
            "and would void the entire transport choice");
        cookieStore.Container.GetAllCookies()
            .Should().NotContain(cookie => cookie.Value.Contains(verifier, StringComparison.Ordinal),
                "the verifier is memory-only for the life of ONE sign-in: it is never written to the " +
                "cookie container, which CookieSessionStore persists to disk");

        await sut.SignInWithOidcAsync(Guid.NewGuid());
        exchanged.Should().HaveCount(2);
        exchanged[1].BindingVerifier.Should().NotBe(verifier);
    }

    private static FakeAuthApiClient BindingEnforcingPasskeyApi()
    {
        var commitments = new Dictionary<string, string>(StringComparer.Ordinal);
        var issued = 0;

        void RequireBinding(string challengeToken, string? bindingVerifier)
        {
            if (string.IsNullOrEmpty(bindingVerifier)
                || !commitments.TryGetValue(challengeToken, out var expected)
                || !string.Equals(bindingVerifier, expected, StringComparison.Ordinal))
            {
                throw new ApiException(401, "expired_challenge");
            }
        }

        return new FakeAuthApiClient
        {
            LoginHandler = (_, request, _) =>
            {
                if (string.IsNullOrWhiteSpace(request.BindingVerifier))
                {
                    throw new ApiException(400, "binding_verifier_required");
                }

                var token = $"challenge-token-{++issued}";
                commitments[token] = request.BindingVerifier;
                return Task.FromResult(new LoginClientResponse(
                    false, true, token, null, ["webauthn", "totp"]));
            },
            BeginAssertionHandler = (_, request, _) =>
            {
                RequireBinding(request.ChallengeToken, request.BindingVerifier);
                return Task.FromResult(new WebAuthnBeginAssertionResponse(
                    request.ChallengeToken, "{\"challenge\":\"AAAA\"}"));
            },
            VerifyAssertionHandler = (_, request, _) =>
            {
                RequireBinding(request.ChallengeToken, request.BindingVerifier);
                return Task.FromResult(new LoginClientResponse(
                    false, false, null, TestData.DefaultUser, null));
            },
        };
    }

    [Fact]
    public async Task BeginPasskeyAsync_asks_the_backend_for_options_against_the_current_base_url()
    {
        string? observedBaseUrl = null;
        var authApi = new FakeAuthApiClient
        {
            BeginAssertionHandler = (baseUrl, request, _) =>
            {
                observedBaseUrl = baseUrl;
                return Task.FromResult(new WebAuthnBeginAssertionResponse(request.ChallengeToken, "{\"challenge\":\"AAAA\"}"));
            },
        };
        var sut = BuildSut(authApi, new FakeCookieSessionStore());
        await sut.SetBaseUrlAsync("https://home.example.test/");

        var begin = await sut.BeginPasskeyAsync("challenge-token");

        observedBaseUrl.Should().Be(
            "https://home.example.test",
            "the address is the session service's to know; a caller that guessed it would break the moment the "
            + "user edits it");
        begin.ChallengeToken.Should().Be("challenge-token", "the parent token is echoed back, never replaced");
        begin.OptionsJson.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task BeginPasskeyAsync_carries_the_binding_verifier_the_login_minted()
    {
        var authApi = new FakeAuthApiClient();
        var binding = new ChallengeBinding();
        var sut = BuildSut(authApi, new FakeCookieSessionStore(), challengeBinding: binding);
        var minted = binding.Mint();

        await sut.BeginPasskeyAsync("challenge-token");

        authApi.BeginAssertionCalls.Should().Be(1);
        authApi.LastBeginAssertionRequest!.ChallengeToken.Should().Be("challenge-token");
        authApi.LastBeginAssertionRequest.BindingVerifier.Should().Be(
            minted,
            "begin-assertion is binding-gated (WebAuthnService.cs:293) and the server fails CLOSED on an empty "
            + "verifier — an unset one is a 401 on every passkey login, with binding_missing visible only in the "
            + "server's audit log");
    }

    [Fact]
    public async Task CompletePasskeyAsync_carries_the_binding_verifier_the_login_minted()
    {
        var authApi = new FakeAuthApiClient();
        var binding = new ChallengeBinding();
        var sut = BuildSut(authApi, new FakeCookieSessionStore(), challengeBinding: binding);
        var minted = binding.Mint();

        await sut.CompletePasskeyAsync("challenge-token", "{\"id\":\"assertion\"}");

        authApi.VerifyAssertionCalls.Should().Be(1);
        authApi.LastVerifyAssertionRequest!.ChallengeToken.Should().Be("challenge-token");
        authApi.LastVerifyAssertionRequest.AssertionResponseJson.Should().Be(
            "{\"id\":\"assertion\"}",
            "the platform authenticator's output crosses this layer VERBATIM — one round of re-encoding fails "
            + "every server-side check");
        authApi.LastVerifyAssertionRequest.BindingVerifier.Should().Be(minted);
    }

    [Fact]
    public void The_verifier_is_never_a_parameter_of_either_passkey_method()
    {
        foreach (var name in new[] { nameof(ISessionService.BeginPasskeyAsync), nameof(ISessionService.CompletePasskeyAsync) })
        {
            var parameters = typeof(ISessionService).GetMethod(name)!.GetParameters();

            parameters.Should().NotContain(
                p => p.Name!.Contains("verifier", StringComparison.OrdinalIgnoreCase)
                    || p.Name!.Contains("binding", StringComparison.OrdinalIgnoreCase),
                "{0} reads the verifier from this process's own memory and from nowhere else", name);
        }
    }

    [Fact]
    public async Task A_passkey_second_factor_cannot_be_completed_without_the_binding_verifier_the_login_minted()
    {
        var authApi = BindingEnforcingPasskeyApi();
        var binding = new ChallengeBinding();
        var cookieStore = new FakeCookieSessionStore();
        var sut = BuildSut(authApi, cookieStore, challengeBinding: binding);

        var login = await sut.LoginAsync("alex", "password");

        login.Requires2Fa.Should().BeTrue();
        login.User.Should().BeNull("a challenge is not a session");

        var begin = await sut.BeginPasskeyAsync(login.ChallengeToken!);
        var completed = await sut.CompletePasskeyAsync(login.ChallengeToken!, "{\"id\":\"assertion\"}");

        begin.OptionsJson.Should().NotBeNullOrWhiteSpace("the begin door answered rather than refusing");
        completed.User.Should().NotBeNull();
        sut.IsAuthenticated.Should().BeTrue();
        cookieStore.HasPersistedCookie.Should().BeTrue(
            "a verified assertion is a completed login; the rv_session cookie the backend set must survive a "
            + "cold start");
        binding.Verifier.Should().BeNull(
            "the challenge is spent, so its verifier is worth nothing and must not be left lying in memory for "
            + "the rest of the process — the same rule the TOTP door already follows");
    }

    [Fact]
    public async Task A_passkey_verifier_from_a_different_sign_in_attempt_is_refused_rather_than_accepted()
    {
        var authApi = BindingEnforcingPasskeyApi();
        var binding = new ChallengeBinding();
        var cookieStore = new FakeCookieSessionStore();
        var sut = BuildSut(authApi, cookieStore, challengeBinding: binding);

        var plantedChallenge = (await sut.LoginAsync("mallory", "password")).ChallengeToken!;
        await sut.LoginAsync("alex", "password");

        var begin = () => sut.BeginPasskeyAsync(plantedChallenge);
        var complete = () => sut.CompletePasskeyAsync(plantedChallenge, "{\"id\":\"assertion\"}");

        (await begin.Should().ThrowAsync<ApiException>()).Which.Message.Should().Be("expired_challenge");
        (await complete.Should().ThrowAsync<ApiException>()).Which.Message.Should().Be("expired_challenge");
        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.PersistCalls.Should().Be(0);
    }

    [Fact]
    public async Task CompletePasskeyAsync_persists_the_session_cookie_and_records_the_user()
    {
        var authApi = new FakeAuthApiClient();
        var cookieStore = new FakeCookieSessionStore();
        var sut = BuildSut(authApi, cookieStore);

        var response = await sut.CompletePasskeyAsync("challenge-token", "{\"id\":\"assertion\"}");

        response.User.Should().NotBeNull();
        sut.IsAuthenticated.Should().BeTrue();
        cookieStore.HasPersistedCookie.Should().BeTrue(
            "a verified assertion is a completed login; the rv_session cookie the backend set must survive a cold start");
    }

    [Fact]
    public async Task CompletePasskeyAsync_raises_a_change_that_is_NOT_a_teardown()
    {
        var authApi = new FakeAuthApiClient();
        var sut = BuildSut(authApi, new FakeCookieSessionStore());
        var raises = new List<EventArgs>();
        sut.SessionChanged += (_, e) => raises.Add(e);

        await sut.CompletePasskeyAsync("challenge-token", "{\"id\":\"assertion\"}");

        raises.Should().ContainSingle().Which.Should().BeOfType<SessionChangedEventArgs>()
            .Which.IsAuthoritativeTeardown.Should().BeFalse(
                "this is a session APPEARING; only ClearSessionInternalAsync may claim a proven teardown");
    }

    [Fact]
    public async Task CompletePasskeyAsync_without_a_user_persists_nothing_and_returns_the_shape_verbatim()
    {
        var authApi = new FakeAuthApiClient
        {
            VerifyAssertionHandler = (_, _, _) =>
                Task.FromResult(new LoginClientResponse(true, false, null, null, null)),
        };
        var cookieStore = new FakeCookieSessionStore();
        var sut = BuildSut(authApi, cookieStore);

        var response = await sut.CompletePasskeyAsync("challenge-token", "{\"id\":\"assertion\"}");

        sut.IsAuthenticated.Should().BeFalse();
        cookieStore.PersistCalls.Should().Be(0,
            "a response that issued no session must leave the app exactly as it was — same rule as LoginAsync");
        response.RequiresPasswordChange.Should().BeTrue(
            "the caller cannot route a user into the rotation it never got told about");
    }

    [Fact]
    public async Task A_rejected_passkey_assertion_keeps_the_verifier_so_the_retry_can_succeed()
    {
        var binding = new ChallengeBinding();
        var authApi = new FakeAuthApiClient
        {
            VerifyAssertionHandler = (_, _, _) => throw new ApiException(401, "unknown_credential"),
        };
        var cookieStore = new FakeCookieSessionStore();
        var sut = BuildSut(authApi, cookieStore, challengeBinding: binding);
        var minted = binding.Mint();

        var act = () => sut.CompletePasskeyAsync("challenge-token", "{\"id\":\"assertion\"}");

        await act.Should().ThrowAsync<ApiException>();
        binding.Verifier.Should().Be(minted, "the challenge is still live and the user may present another key");
        cookieStore.PersistCalls.Should().Be(0);
        sut.IsAuthenticated.Should().BeFalse();
    }

    [Theory]
    [InlineData("expired_challenge")]
    [InlineData("unknown_credential")]
    [InlineData("webauthn_not_configured")]
    public async Task A_passkey_rejection_reaches_the_caller_as_the_servers_own_detail_unwrapped(string detail)
    {
        var authApi = new FakeAuthApiClient
        {
            BeginAssertionHandler = (_, _, _) => throw new ApiException(401, detail),
            VerifyAssertionHandler = (_, _, _) => throw new ApiException(401, detail),
        };
        var sut = BuildSut(authApi, new FakeCookieSessionStore());

        var begin = () => sut.BeginPasskeyAsync("challenge-token");
        var complete = () => sut.CompletePasskeyAsync("challenge-token", "{\"id\":\"assertion\"}");

        (await begin.Should().ThrowAsync<ApiException>()).Which.Message.Should().Be(detail);
        (await complete.Should().ThrowAsync<ApiException>()).Which.Message.Should().Be(detail);
        (await complete.Should().ThrowAsync<ApiException>()).Which.StatusCode.Should().Be(401);
    }

    private static string? ExtractQueryParameter(string url, string parameterName)
    {
        var queryStart = url.IndexOf('?');
        if (queryStart < 0)
        {
            return null;
        }

        foreach (var pair in url[(queryStart + 1)..].Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && string.Equals(pair[..eq], parameterName, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return null;
    }

    public enum ProbeAnswer
    {
        Unreachable,
        TimedOut,
        ServerError,
    }

    [Theory]
    [InlineData(ProbeAnswer.Unreachable)]
    [InlineData(ProbeAnswer.TimedOut)]
    [InlineData(ProbeAnswer.ServerError)]
    public async Task A_stored_session_the_server_did_not_judge_is_unconfirmed_and_not_signed_out(ProbeAnswer answer)
    {
        var sut = BuildSut(
            new FakeAuthApiClient
            {
                CurrentUserHandler = (_, _) => throw (answer switch
                {
                    ProbeAnswer.Unreachable => new HttpRequestException("unreachable"),
                    ProbeAnswer.TimedOut => new TaskCanceledException("timed out"),
                    _ => new ApiException((int)HttpStatusCode.BadGateway, "bad gateway"),
                }),
            },
            new FakeCookieSessionStore { HasStoredCookie = true });

        await sut.InitializeAsync();

        sut.Standing.Should().Be(SessionStanding.Unconfirmed);
        sut.IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public async Task Without_a_stored_session_an_unreachable_server_leaves_the_phone_signed_out()
    {
        var sut = BuildSut(
            new FakeAuthApiClient { CurrentUserHandler = (_, _) => throw new HttpRequestException("unreachable") },
            new FakeCookieSessionStore { HasStoredCookie = false });

        await sut.InitializeAsync();

        sut.Standing.Should().Be(SessionStanding.SignedOut);
    }

    [Fact]
    public async Task A_refused_session_is_signed_out()
    {
        var sut = BuildSut(
            new FakeAuthApiClient
            {
                CurrentUserHandler = (_, _) => throw new ApiException((int)HttpStatusCode.Unauthorized, "Unauthenticated"),
            },
            new FakeCookieSessionStore { HasStoredCookie = true });

        await sut.InitializeAsync();

        sut.Standing.Should().Be(SessionStanding.SignedOut);
    }

    [Fact]
    public async Task The_standing_follows_a_sign_in_and_a_sign_out()
    {
        var sut = BuildSut(new FakeAuthApiClient(), new FakeCookieSessionStore { HasStoredCookie = true });
        sut.Standing.Should().Be(SessionStanding.Unconfirmed, "nobody has asked the server yet");

        await sut.InitializeAsync();
        sut.Standing.Should().Be(SessionStanding.SignedIn);

        await sut.LogoutAsync();
        sut.Standing.Should().Be(SessionStanding.SignedOut);
    }
}
