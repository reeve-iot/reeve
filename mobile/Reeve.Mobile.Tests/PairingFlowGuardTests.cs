using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class PairingFlowGuardTests
{
    [Fact]
    public async Task The_zero_alerts_assertion_is_measured_against_a_fake_that_can_actually_see_an_alert()
    {
        var dialogs = new FakeDialogService();
        var api = new FakeOnboardingApiClient();
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var offer = new DeviceOnboardingOfferDto("k", Guid.NewGuid(), "Hub", new DeviceOnboardingContextDto());

        api.OffersHandler = _ => Task.FromResult<IReadOnlyList<DeviceOnboardingOfferDto>>([offer]);
        api.SessionHandler = (id, _) => Task.FromResult(new DeviceOnboardingSessionDto(
            id, "k", Guid.NewGuid(), DeviceOnboardingSessionState.Failed,
            null, DeviceOnboardingFailureReasonKind.Terminal, "commissioning failed", null));

        var vm = new OnboardingViewModel(
            api,
            new OnboardingHandlerRegistry([handler]),
            dialogs,
            new FakeNavigator(),
            new FakeSettingsService(),
            (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });

        await vm.LoadOffersAsync();
        await vm.StartAsync(vm.Offers.Single());

        vm.Outcome.Should().NotBeNull("the failure must land as a typed outcome, not as nothing at all");
        vm.Outcome!.Cause.Should().NotContain(
            "commissioning failed", "the server's raw lowercase fragment is never surfaced");
        dialogs.Alerts.Should().BeEmpty("the failure path renders a step-shaped body, never a modal");
        dialogs.Prompts.Should().BeEmpty(
            "…and never a PROMPT either. The fake records prompts, so this half of the seam "
            + "is asserted against a list that prompts can be added to");

        var unknown = new DeviceOnboardingOfferDto(
            "not-a-kind", Guid.NewGuid(), "Mystery", new DeviceOnboardingContextDto());

        await vm.StartAsync(new OnboardingOfferItem(unknown, "Mystery"));

        dialogs.Alerts.Should().ContainSingle(
            "the unrecognised-kind refusal is the allowlisted dialog — and its presence here is what proves the "
            + "emptiness assertion above was a measurement rather than a blind spot")
            .Which.Title.Should().Be("Update required");

        await dialogs.DisplayPromptAsync("Name this device", "What should Reeve call it?");
        dialogs.Prompts.Should().ContainSingle(
            "…and the prompt assertion above must be a measurement too")
            .Which.Title.Should().Be("Name this device");
    }
}
