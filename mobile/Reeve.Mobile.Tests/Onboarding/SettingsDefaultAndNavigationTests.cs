using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public class OnboardingNavigationTests
{
    private readonly FakeOnboardingApiClient _apiClient = new();
    private readonly FakeDialogService _dialogService = new();
    private readonly FakeNavigator _navigator = new();
    private readonly FakeSettingsService _settingsService = new();

    private static DeviceOnboardingOfferDto Offer(string kind, string displayName, Guid? pluginInstanceId = null)
        => new(kind, pluginInstanceId ?? Guid.NewGuid(), displayName, new DeviceOnboardingContextDto());

    private static DeviceOnboardingSessionDto Session(
        DeviceOnboardingSessionState status,
        string? deviceRef = null,
        DeviceOnboardingFailureReasonKind failureKind = DeviceOnboardingFailureReasonKind.None,
        string? failureReason = null)
        => new("sess-1", "k", Guid.NewGuid(), status, null, failureKind, failureReason, deviceRef);

    private OnboardingViewModel CreateViewModel(params IOnboardingHandler[] handlers)
    {
        var registry = new OnboardingHandlerRegistry(handlers);
        return new OnboardingViewModel(
            _apiClient, registry, _dialogService, _navigator, _settingsService, (_, _) => Task.CompletedTask);
    }

    private async Task<OnboardingViewModel> LoadedViewModelAsync(FakeOnboardingHandler handler, params DeviceOnboardingOfferDto[] offers)
    {
        _apiClient.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(offers);
        var vm = CreateViewModel(handler);
        await vm.LoadOffersAsync();
        return vm;
    }

    [Fact]
    public async Task StartAsync_SessionSucceedsWithDeviceRef_EntersStepFour_AndFinishNavigates()
    {
        var deviceId = Guid.NewGuid();
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var offer = Offer("k", "Device");
        var call = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            call++;
            return call < 2
                ? Task.FromResult(Session(DeviceOnboardingSessionState.Commissioning))
                : Task.FromResult(Session(DeviceOnboardingSessionState.Succeeded, deviceRef: deviceId.ToString()));
        };

        var vm = await LoadedViewModelAsync(handler, offer);
        await vm.StartAsync(vm.Offers.Single());

        call.Should().BeGreaterThanOrEqualTo(2, "the Commissioning poll must NOT settle the flow — only succeeded does");
        vm.Step.Should().Be(OnboardingWizardStep.WhereItLives, "a correlated success advances to step 4, it does not navigate");
        vm.CorrelatedDeviceId.Should().Be(deviceId);
        _navigator.LastRoute.Should().BeNull("navigation waits for the explicit finish");
        vm.IsCommissioning.Should().BeFalse("progress clears once the session settles");

        await vm.FinishAsync();

        _navigator.LastRoute.Should().Be("device");
        _navigator.LastDeviceId.Should().Be(deviceId);
    }

    [Fact]
    public async Task StartAsync_WhileCommissioning_ShowsProgress()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var offer = Offer("k", "Device");
        var vm = await LoadedViewModelAsync(handler, offer);

        var progressWhileCommissioning = false;
        var call = 0;
        _apiClient.SessionHandler = (_, _) =>
        {
            call++;
            if (call == 1)
            {
                progressWhileCommissioning = vm.IsCommissioning;
                return Task.FromResult(Session(DeviceOnboardingSessionState.Commissioning));
            }

            return Task.FromResult(Session(DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));
        };

        await vm.StartAsync(vm.Offers.Single());

        progressWhileCommissioning.Should().BeTrue("IsCommissioning must be set while the session is being polled");
        vm.IsCommissioning.Should().BeFalse();
    }

    [Fact]
    public async Task StartAsync_SessionFailedUnreachable_ShowsWifiOnlyCause_DoesNotNavigate()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var offer = Offer("k", "Device");
        _apiClient.SessionHandler = (_, _) => Task.FromResult(Session(
            DeviceOnboardingSessionState.Failed,
            failureKind: DeviceOnboardingFailureReasonKind.Terminal,
            failureReason: "Device could not be reached over IP after commissioning (Thread network)."));

        var vm = await LoadedViewModelAsync(handler, offer);
        await vm.StartAsync(vm.Offers.Single());

        _navigator.LastRoute.Should().BeNull("a failed session must not navigate");
        _dialogService.Alerts.Should().BeEmpty("the failure path raises no dialog at all");
        vm.Outcome.Should().NotBeNull();
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.NotReachable);
        vm.Outcome.Cause.Should().Contain("Wi-Fi only");
        vm.IsCommissioning.Should().BeFalse();
    }

    [Fact]
    public async Task StartAsync_SessionFailedOther_ShowsAuthoredCause_NeverTheRawServerReason()
    {
        const string rawServerReason = "The commissioning window closed before pairing completed.";
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var offer = Offer("k", "Device");
        _apiClient.SessionHandler = (_, _) => Task.FromResult(Session(
            DeviceOnboardingSessionState.Failed,
            failureKind: DeviceOnboardingFailureReasonKind.Terminal,
            failureReason: rawServerReason));

        var vm = await LoadedViewModelAsync(handler, offer);
        await vm.StartAsync(vm.Offers.Single());

        _navigator.LastRoute.Should().BeNull();
        _dialogService.Alerts.Should().BeEmpty("the failure path raises no dialog at all");
        vm.Outcome.Should().NotBeNull();
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.SetupFailed);
        vm.Outcome.Cause.Should().NotContain(rawServerReason, "the server's own text is never surfaced");
        vm.Outcome.Cause.Should().NotBeNullOrWhiteSpace();
        vm.Outcome.ActionLabel.Should().Be("Try again", "a failure names one action, not none and not two");
    }

    [Fact]
    public async Task StartAsync_NullSessionId_DoesNothingFurther()
    {
        var handler = new FakeOnboardingHandler("k");
        var offer = Offer("k", "Device");
        var sessionPolled = false;
        _apiClient.SessionHandler = (_, _) =>
        {
            sessionPolled = true;
            return Task.FromResult(Session(DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString()));
        };

        var vm = await LoadedViewModelAsync(handler, offer);
        await vm.StartAsync(vm.Offers.Single());

        sessionPolled.Should().BeFalse("a null session id means nothing was created to poll");
        _navigator.LastRoute.Should().BeNull();
        _dialogService.Alerts.Should().BeEmpty();
        handler.StartedOffers.Should().ContainSingle();
    }

    [Fact]
    public async Task StartAsync_SessionNeverSettles_ShowsBoundedLongWaitBody_DoesNotNavigate()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var offer = Offer("k", "Device");
        _apiClient.SessionHandler = (_, _) => Task.FromResult(Session(DeviceOnboardingSessionState.Commissioning));

        var vm = await LoadedViewModelAsync(handler, offer);
        await vm.StartAsync(vm.Offers.Single());

        _navigator.LastRoute.Should().BeNull("an un-correlated session must not navigate");
        _dialogService.Alerts.Should().BeEmpty("the never-settles path raises no dialog at all");
        vm.Outcome.Should().NotBeNull();
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.StillFinishing);
        vm.Step.Should().Be(OnboardingWizardStep.SettingItUp, "the long wait keeps the spine on the step it happened in");
        vm.IsCommissioning.Should().BeFalse();
    }

    [Fact]
    public async Task StartAsync_ExplicitTap_OnboardsTappedOffer_EvenWithStoredDefault()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var offerA = Offer("k", "Hub", idA);
        var offerB = Offer("k", "Hub", idB);
        var handler = new FakeOnboardingHandler("k");
        await _settingsService.SetDefaultOnboardingInstanceAsync("k", idA);

        var vm = await LoadedViewModelAsync(handler, offerA, offerB);
        var tappedB = vm.Offers.First(o => o.Offer.PluginInstanceId == idB);
        await vm.StartAsync(tappedB);

        handler.StartedOffers.Should().ContainSingle()
            .Which.PluginInstanceId.Should().Be(idB,
                "an explicit per-offer tap must onboard the TAPPED instance — the stored default (A) must never override it");
    }

    [Fact]
    public async Task StartAsync_WithoutStoredDefault_UsesTappedOffer()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var offerA = Offer("k", "Hub", idA);
        var offerB = Offer("k", "Hub", idB);
        var handler = new FakeOnboardingHandler("k");

        var vm = await LoadedViewModelAsync(handler, offerA, offerB);
        var tappedA = vm.Offers.First(o => o.Offer.PluginInstanceId == idA);
        await vm.StartAsync(tappedA);

        handler.StartedOffers.Should().ContainSingle().Which.PluginInstanceId.Should().Be(idA);
    }

    [Fact]
    public async Task StartDefault_OnboardsStoredDefaultInstance_WithoutPrompting()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var offerA = Offer("k", "Hub", idA);
        var offerB = Offer("k", "Hub", idB);
        var handler = new FakeOnboardingHandler("k");
        await _settingsService.SetDefaultOnboardingInstanceAsync("k", idB);

        var vm = await LoadedViewModelAsync(handler, offerA, offerB);
        await vm.StartDefaultAsync("k");

        handler.StartedOffers.Should().ContainSingle()
            .Which.PluginInstanceId.Should().Be(idB, "the one-tap default path onboards the stored default instance");
    }

    [Fact]
    public async Task StartDefault_WithNoStoredDefault_IsNoOp()
    {
        var handler = new FakeOnboardingHandler("k");
        var vm = await LoadedViewModelAsync(handler, Offer("k", "Hub", Guid.NewGuid()), Offer("k", "Hub", Guid.NewGuid()));

        await vm.StartDefaultAsync("k");

        handler.StartedOffers.Should().BeEmpty("with no stored default there is no unambiguous instance to one-tap add");
    }

    [Fact]
    public async Task StartAsync_SucceededWithNullDeviceRef_DoesNotNavigate_ShowsNeutralTypedState()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var offer = Offer("k", "Device");
        _apiClient.SessionHandler = (_, _) => Task.FromResult(Session(DeviceOnboardingSessionState.Succeeded, deviceRef: null));

        var vm = await LoadedViewModelAsync(handler, offer);
        var act = async () => await vm.StartAsync(vm.Offers.Single());

        await act.Should().NotThrowAsync();
        _navigator.LastRoute.Should().BeNull("a succeeded session with no device ref must not navigate");
        _dialogService.Alerts.Should().BeEmpty("the success-anomaly path raises no dialog at all");
        vm.Outcome.Should().NotBeNull();
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.AddedWillAppear);
        vm.Step.Should().NotBe(OnboardingWizardStep.WhereItLives, "there is no device to put in a room");
        vm.CorrelatedDeviceId.Should().BeNull();
        vm.IsCommissioning.Should().BeFalse();
    }

    [Fact]
    public async Task StartAsync_SucceededWithNonGuidDeviceRef_DoesNotNavigate_ShowsNeutralTypedState()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var offer = Offer("k", "Device");
        _apiClient.SessionHandler = (_, _) => Task.FromResult(Session(DeviceOnboardingSessionState.Succeeded, deviceRef: "not-a-guid"));

        var vm = await LoadedViewModelAsync(handler, offer);
        var act = async () => await vm.StartAsync(vm.Offers.Single());

        await act.Should().NotThrowAsync();
        _navigator.LastRoute.Should().BeNull("a non-Guid device ref must not navigate");
        _dialogService.Alerts.Should().BeEmpty("the success-anomaly path raises no dialog at all");
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.AddedWillAppear);
        vm.Step.Should().NotBe(OnboardingWizardStep.WhereItLives);
        vm.IsCommissioning.Should().BeFalse();
    }

    [Fact]
    public async Task StartAsync_WhileCommissioning_SecondTapIsNoOp()
    {
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var offer = Offer("k", "Device");
        var vm = await LoadedViewModelAsync(handler, offer);

        var reentered = false;
        var call = 0;
        _apiClient.SessionHandler = async (_, cancellationToken) =>
        {
            call++;
            if (call == 1)
            {
                vm.IsCommissioning.Should().BeTrue();
                vm.CanStart.Should().BeFalse("the offer list is disabled while a commission is in flight");

                await vm.StartAsync(vm.Offers.Single(), cancellationToken);
                reentered = true;
                return Session(DeviceOnboardingSessionState.Commissioning);
            }

            return Session(DeviceOnboardingSessionState.Succeeded, deviceRef: Guid.NewGuid().ToString());
        };

        await vm.StartAsync(vm.Offers.Single());

        reentered.Should().BeTrue("the re-entrant tap must have been attempted mid-commission");
        handler.StartedOffers.Should().ContainSingle("a re-entrant tap during an in-flight commission must not start a second session");
        vm.CanStart.Should().BeTrue("commissioning has settled, so the list is tappable again");
    }
}

public class SettingsDefaultPickerTests
{
    private readonly FakeReeveApiClient _reeve = new();
    private readonly FakeDialogService _dialog = new();
    private readonly FakeGeolocationService _geo = new();
    private readonly FakeSettingsService _settings = new();
    private readonly FakeBiometricAuthenticator _biometric = new();
    private readonly FakeOnboardingApiClient _onboarding = new();

    private static DeviceOnboardingOfferDto Offer(string kind, string displayName, Guid id)
        => new(kind, id, displayName, new DeviceOnboardingContextDto());

    private SettingsViewModel CreateViewModel() =>
        new(_reeve, _dialog, _geo, _settings, _biometric, _onboarding, new FakeAppVersionProvider(), new RecordingBabyMonitorSessions());

    [Fact]
    public async Task LoadOnboardingDefaults_OnlyBuildsPickers_ForKindsWithTwoOrMoreOffers()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        _onboarding.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(
        [
            Offer("k", "Living Hub", idA),
            Offer("k", "Bedroom Hub", idB),
            Offer("solo", "Only One", Guid.NewGuid()),
        ]);

        var vm = CreateViewModel();
        await vm.LoadOnboardingDefaultsAsync();

        vm.HasOnboardingDefaults.Should().BeTrue();
        vm.OnboardingDefaults.Should().ContainSingle("only a kind with ≥2 offers offers a default choice");
        var picker = vm.OnboardingDefaults.Single();
        picker.Kind.Should().Be("k");
        picker.Choices.Should().HaveCount(2);
    }

    [Fact]
    public async Task SelectingADefault_PersistsIt_AndIsReadBack()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        _onboarding.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(
        [
            Offer("k", "Living Hub", idA),
            Offer("k", "Bedroom Hub", idB),
        ]);

        var vm = CreateViewModel();
        await vm.LoadOnboardingDefaultsAsync();
        var picker = vm.OnboardingDefaults.Single();

        picker.SelectedChoice = picker.Choices.Single(c => c.PluginInstanceId == idB);

        (await _settings.GetDefaultOnboardingInstanceAsync("k")).Should().Be(idB, "a user selection persists the default");

        var reloaded = CreateViewModel();
        await reloaded.LoadOnboardingDefaultsAsync();
        reloaded.OnboardingDefaults.Single().SelectedChoice!.PluginInstanceId.Should().Be(idB);
    }

    [Fact]
    public async Task LoadOnboardingDefaults_WithNoMultiOfferKind_LeavesSectionHidden()
    {
        _onboarding.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>(
        [
            Offer("k", "Only One", Guid.NewGuid()),
        ]);

        var vm = CreateViewModel();
        await vm.LoadOnboardingDefaultsAsync();

        vm.OnboardingDefaults.Should().BeEmpty();
        vm.HasOnboardingDefaults.Should().BeFalse();
    }
}

public class OnboardingResumeSweepTests
{
    [Fact]
    public async Task ResumeAllPendingAsync_CallsEveryHandler()
    {
        var a = new FakeOnboardingHandler("a");
        var b = new FakeOnboardingHandler("b");
        var registry = new OnboardingHandlerRegistry([a, b]);

        await registry.ResumeAllPendingAsync();

        a.ResumePendingCallCount.Should().Be(1);
        b.ResumePendingCallCount.Should().Be(1);
    }

    [Fact]
    public async Task ResumeAllPendingAsync_AThrowingHandler_DoesNotBreakTheLoop()
    {
        var bad = new FakeOnboardingHandler("bad") { ResumePendingBehavior = _ => throw new InvalidOperationException("boom") };
        var good = new FakeOnboardingHandler("good");
        var registry = new OnboardingHandlerRegistry([bad, good]);

        var act = async () => await registry.ResumeAllPendingAsync();

        await act.Should().NotThrowAsync();
        good.ResumePendingCallCount.Should().Be(1, "one bad handler must not stop the sweep");
    }
}
