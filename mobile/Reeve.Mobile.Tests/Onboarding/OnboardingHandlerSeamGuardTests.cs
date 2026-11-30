using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class OnboardingHandlerSeamGuardTests
{
    [Fact]
    public async Task A_handler_that_reports_no_phase_earns_no_step_two_claim_for_its_whole_run()
    {
        var silent = await RunAsync(report: false);

        silent.Step.Should().Be(
            OnboardingWizardStep.Choosing,
            "the wizard is TOLD its step and never asserts one. A handler that says nothing has not said a "
            + "session exists, so the spine stays on step 1 — the only step allowed to promise nothing at all");
        silent.CanStop.Should().BeFalse(
            "and therefore no stop: the cancel must never be offered over an attempt with no session to cancel");
        silent.ShowsClock.Should().BeFalse(
            "nor a count-up: there is no wait for THIS device to measure yet (reqs 4/5)");
        silent.Reassurance.Should().NotBe(
            OnboardingViewModel.StopReassuranceText,
            "…and above all not step 2's 'nothing is left half-finished', which is a promise about a session that "
            + "does not exist");
        silent.SessionId.Should().BeNull(
            "the wizard has not learned a session id either — it would arrive with the RETURN value, minutes later. "
            + "That is exactly why the spine may not have moved");
        silent.IsPreparing.Should().BeTrue(
            "what step 1 DOES say is that it is waiting, in one sentence bound to IsPreparing — an honest, "
            + "unstoppable, uninstructed wait is the whole of the degradation");

        var reporting = await RunAsync(report: true);

        reporting.CanStop.Should().BeFalse(
            "the reporting handler retires the stop at the hand-off — the same code, the same view-model, the only "
            + "difference being the report. Without this half, the assertion above could be measuring anything");
        reporting.Step.Should().Be(OnboardingWizardStep.SettingItUp, "the hand-off IS step 3");
        reporting.Reassurance.Should().Be(
            OnboardingViewModel.LeaveWhileSettingUpText, "and step 3 says the user may simply close the wizard");
        reporting.SessionId.Should().Be(
            "sess-f218", "the id arrives with SessionCreated, while the row is still cancellable");
    }

    private static async Task<Observed> RunAsync(bool report)
    {
        var api = new FakeOnboardingApiClient();
        var offer = new DeviceOnboardingOfferDto("k", Guid.NewGuid(), "Hub", new DeviceOnboardingContextDto());
        OnboardingViewModel? vm = null;
        FakeOnboardingHandler? handler = null;
        Observed observed = default;

        handler = new FakeOnboardingHandler("k")
        {
            StartOnboardingBehavior = (_, _) =>
            {
                if (report)
                {
                    handler!.Report(OnboardingHandlerPhase.SessionCreated, "sess-f218");
                    handler.Report(OnboardingHandlerPhase.HandingOffToServer, "sess-f218");
                }

                observed = new Observed(
                    vm!.CanStop && vm.StopCommand.CanExecute(null),
                    vm.Step,
                    vm.WaitingReassurance,
                    vm.CurrentSessionId,
                    vm.ShowsClock,
                    vm.IsPreparing);

                return Task.FromResult<string?>("sess-f218");
            },
        };

        api.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([offer]);
        api.SessionHandler = (id, _) => Task.FromResult(new DeviceOnboardingSessionDto(
            id, "k", Guid.NewGuid(), DeviceOnboardingSessionState.Succeeded,
            null, DeviceOnboardingFailureReasonKind.None, null, Guid.NewGuid().ToString()));

        vm = new OnboardingViewModel(
            api,
            new OnboardingHandlerRegistry([handler]),
            new FakeDialogService(),
            new FakeNavigator(),
            new FakeSettingsService(),
            (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });

        await vm.LoadOffersAsync();
        await vm.StartAsync(vm.Offers.Single());

        return observed;
    }

    private readonly record struct Observed(
        bool CanStop,
        OnboardingWizardStep Step,
        string Reassurance,
        string? SessionId,
        bool ShowsClock,
        bool IsPreparing);
}
