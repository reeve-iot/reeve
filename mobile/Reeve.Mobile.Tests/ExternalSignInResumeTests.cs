using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Navigation;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class ExternalSignInResumeTests
{
    private static readonly OidcProviderSummaryResponse Authentik =
        new(Guid.Parse("11111111-1111-4111-8111-111111111111"), "Authentik");

    private static readonly Uri SuccessfulCallback =
        new("dev.reeve-iot.mobile://auth-callback?handoff=one-time-handoff");

    private sealed class BrowserThatNeverCallsBack : IOidcAuthenticator
    {
        private readonly TaskCompletionSource<Uri> callback = new();

        public int Launches { get; private set; }

        public CancellationToken ObservedToken { get; private set; }

        public bool CallbackDelivered => callback.Task.IsCompleted;

        public Task<Uri> AuthenticateAsync(Uri startUri, Uri callbackUri, CancellationToken cancellationToken = default)
        {
            Launches++;
            ObservedToken = cancellationToken;
            return callback.Task;
        }

        public void DeliverCallback(Uri uri) => callback.TrySetResult(uri);
    }

    private sealed class ControlledGrace
    {
        private readonly TaskCompletionSource armed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource elapsed = new();

        public TimeSpan? Requested { get; private set; }

        public Task Armed => armed.Task;

        public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            Requested = duration;
            armed.TrySetResult();
            return elapsed.Task;
        }

        public void Elapse() => elapsed.TrySetResult();
    }

    private sealed record Harness(
        LoginViewModel Sut,
        BrowserThatNeverCallsBack Browser,
        ExternalSignInWatchdog Watchdog,
        ControlledGrace Grace,
        AppLifecycleManager Lifecycle,
        FakeAuthApiClient Api,
        FakeNavigator Navigator,
        FakeCookieSessionStore CookieStore,
        ChallengeBinding Binding);

    private static async Task<Harness> AtTheProviderStepAsync()
    {
        var api = new FakeAuthApiClient
        {
            LoginOptionsHandler = (_, _) => Task.FromResult(new LoginOptionsResponse(true, [Authentik])),
        };
        var browser = new BrowserThatNeverCallsBack();
        var grace = new ControlledGrace();
        var watchdog = new ExternalSignInWatchdog(browser, grace.DelayAsync);
        var lifecycle = new AppLifecycleManager(
            new FakeDeviceUpdatesClient(), new OnboardingHandlerRegistry([]), watchdog, new FakeSettingsService(), new FakeSessionService(),
            new FakeBabyMonitorActivity());
        var cookieStore = new FakeCookieSessionStore();
        var binding = new ChallengeBinding();
        var navigator = new FakeNavigator();

        var sut = new LoginViewModel(
            new SessionService(api, new FakeApiConfigurationStore(), cookieStore, binding, watchdog),
            navigator,
            new FakeBootstrapPasswordFlowState(),
            new TwoFactorChallengeState(),
            binding)
        {
            ServerBaseUrl = "https://reeve.example.local/",
        };

        await sut.ContinueCommand.ExecuteAsync(null);
        sut.ShowOidcProviders.Should().BeTrue("the row under test has to be on screen for this to be the defect");

        return new Harness(sut, browser, watchdog, grace, lifecycle, api, navigator, cookieStore, binding);
    }

    [Fact]
    public async Task A_resume_that_carries_no_callback_must_not_leave_the_sign_in_screen_dead()
    {
        var harness = await AtTheProviderStepAsync();

        var signIn = harness.Sut.SignInWithOidcCommand.ExecuteAsync(Authentik);

        signIn.IsCompleted.Should().BeFalse("the browser is up and the platform leg has not answered");
        harness.Sut.IsBusy.Should().BeTrue();
        harness.Sut.SignInWithOidcCommand.CanExecute(Authentik).Should().BeFalse("the command is still running");

        await harness.Lifecycle.OnSuspendAsync();

        await harness.Lifecycle.OnResumeAsync();

        harness.Grace.Elapse();

        var act = async () => await signIn.WaitAsync(TimeSpan.FromSeconds(5));
        await act.Should().NotThrowAsync("an external sign-in nothing can complete must be abandoned, not awaited forever");

        harness.Grace.Requested.Should().NotBeNull("the abandonment must be a decision taken after a grace, not on the resume itself");

        harness.Browser.CallbackDelivered.Should().BeFalse(
            "nothing was injected into the platform leg — the release must come from the resume alone");

        harness.Sut.IsBusy.Should().BeFalse();
        harness.Sut.SignInWithOidcCommand.CanExecute(Authentik).Should().BeTrue("the provider row must answer a tap again");
        harness.Sut.ErrorMessage.Should().Be(
            LoginViewModel.ExternalSignInCancelledMessage,
            "backing out of the browser has to say so; saying nothing leaves the user stranded");

        var callsBefore = harness.Api.LoginOptionsCalls;
        await harness.Sut.ContinueCommand.ExecuteAsync(null);
        harness.Api.LoginOptionsCalls.Should().Be(callsBefore + 1, "3 Continue taps produced 0 requests on the device");

        var launchesBefore = harness.Browser.Launches;
        var retry = harness.Sut.SignInWithOidcCommand.ExecuteAsync(Authentik);
        harness.Browser.Launches.Should().Be(launchesBefore + 1, "4 provider taps produced 0 browser launches on the device");
        retry.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_callback_that_lands_after_the_resume_must_still_sign_in()
    {
        var harness = await AtTheProviderStepAsync();
        harness.Api.NativeExchangeHandler = (_, _, _) =>
            Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));

        var signIn = harness.Sut.SignInWithOidcCommand.ExecuteAsync(Authentik);

        await harness.Lifecycle.OnSuspendAsync();
        await harness.Lifecycle.OnResumeAsync();
        (await Task.WhenAny(harness.Grace.Armed, Task.Delay(TimeSpan.FromSeconds(5))))
            .Should().BeSameAs(harness.Grace.Armed);

        harness.Browser.DeliverCallback(SuccessfulCallback);
        await signIn.WaitAsync(TimeSpan.FromSeconds(5));

        harness.Navigator.LastRoute.Should().Be("home");
        harness.Sut.ErrorMessage.Should().BeEmpty("this sign-in succeeded; nothing was cancelled");
        harness.Sut.IsBusy.Should().BeFalse();

        harness.Grace.Elapse();
        harness.Navigator.LastRoute.Should().Be("home");
        harness.Sut.ErrorMessage.Should().BeEmpty();
    }

    [Fact]
    public async Task A_result_that_arrives_after_the_abandonment_must_not_sign_the_user_in()
    {
        var harness = await AtTheProviderStepAsync();
        var exchanges = 0;
        harness.Api.NativeExchangeHandler = (_, _, _) =>
        {
            exchanges++;
            return Task.FromResult(new LoginClientResponse(false, false, null, TestData.DefaultUser, null));
        };

        var signIn = harness.Sut.SignInWithOidcCommand.ExecuteAsync(Authentik);
        await harness.Lifecycle.OnSuspendAsync();
        await harness.Lifecycle.OnResumeAsync();
        (await Task.WhenAny(harness.Grace.Armed, Task.Delay(TimeSpan.FromSeconds(5))))
            .Should().BeSameAs(harness.Grace.Armed);
        harness.Grace.Elapse();
        await signIn.WaitAsync(TimeSpan.FromSeconds(5));

        harness.Browser.ObservedToken.IsCancellationRequested.Should().BeTrue(
            "the platform leg is told to stop, so an implementation that CAN hear it does not keep a browser alive");

        harness.Browser.DeliverCallback(SuccessfulCallback);

        exchanges.Should().Be(0, "the hand-off must not be redeemed for a screen the user has moved on from");
        harness.CookieStore.PersistCalls.Should().Be(0, "no session may be created by a result nobody is waiting for");
        harness.Navigator.LastRoute.Should().BeNull("the app must not navigate off a screen the user is using");
        harness.Sut.ErrorMessage.Should().Be(LoginViewModel.ExternalSignInCancelledMessage);
        harness.Binding.Verifier.Should().BeNull("the abandoned attempt's binding verifier is swept with it");
    }

    [Fact]
    public async Task A_platform_cancellation_still_reaches_the_caller_unchanged()
    {
        var cancelling = new FakeOidcAuthenticator { Fault = () => new TaskCanceledException("A task was canceled.") };
        var grace = new ControlledGrace();
        var watchdog = new ExternalSignInWatchdog(cancelling, grace.DelayAsync);

        var act = async () => await watchdog.AuthenticateAsync(
            new Uri("https://reeve.example.local/api/auth/oidc/start"), new Uri("dev.reeve-iot.mobile://auth-callback"));

        await act.Should().ThrowAsync<TaskCanceledException>().WithMessage("A task was canceled.");

        watchdog.OnAppResumed();
        grace.Requested.Should().BeNull("there is no external sign-in to abandon");

        cancelling.CallbackUri = new Uri("dev.reeve-iot.mobile://auth-callback?handoff=second");
        cancelling.Fault = null;
        var second = await watchdog.AuthenticateAsync(
            new Uri("https://reeve.example.local/api/auth/oidc/start"), new Uri("dev.reeve-iot.mobile://auth-callback"));
        second.Should().Be(cancelling.CallbackUri);
    }

    [Fact]
    public void A_resume_with_no_external_sign_in_outstanding_does_nothing()
    {
        var grace = new ControlledGrace();
        var watchdog = new ExternalSignInWatchdog(new BrowserThatNeverCallsBack(), grace.DelayAsync);

        watchdog.OnAppResumed();

        grace.Requested.Should().BeNull();
        grace.Armed.IsCompleted.Should().BeFalse();
    }
}
