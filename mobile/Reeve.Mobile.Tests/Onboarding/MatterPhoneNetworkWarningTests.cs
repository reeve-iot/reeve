using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

public sealed class MatterPhoneNetworkWarningTests
{
    private const string OfferedTlv = "0E08OFFEREDSECRETDATASET";

    private readonly FakeOnboardingApiClient api = new();
    private readonly FakeCommissioningBoundary boundary = new();
    private readonly FakeThreadCredentialsBoundary threadCredentials = new();
    private readonly FakeDialogService dialogs = new();
    private int isPreferredAskedBeforeInitiate = -1;

    private MatterOnboardingHandler Handler() => new(
        api,
        boundary,
        threadCredentials,
        new FakeSecureTokenStorage(),
        dialogs,
        new FakeSessionService
        {
            CurrentUser = TestData.DefaultUser with { Permissions = [MobilePermissions.DevicesOnboard] },
        });

    private static DeviceOnboardingOfferDto ThreadOffer(string tlv = OfferedTlv) => new(
        "matter", Guid.NewGuid(), "Matter", new DeviceOnboardingContextDto(new DeviceOnboardingThreadDatasetDto(tlv, "AABB")));

    public MatterPhoneNetworkWarningTests()
    {
        api.InitiateHandler = (_, _) =>
        {
            isPreferredAskedBeforeInitiate = threadCredentials.IsPreferredAsked.Count;
            return Task.FromResult(new DeviceOnboardingSessionDto(
                "sess", "matter", Guid.NewGuid(), DeviceOnboardingSessionState.Pending, null,
                DeviceOnboardingFailureReasonKind.None, null, null));
        };
        boundary.CommissionHandler = _ => Task.FromResult(new CommissioningMetadata("10.0.0.4", 5540, "20202021", 1, 2, 3));
        api.CompleteHandler = (_, _) => Task.FromResult(new DeviceOnboardingSessionDto(
            "sess", "matter", Guid.NewGuid(), DeviceOnboardingSessionState.Commissioning, "node-1",
            DeviceOnboardingFailureReasonKind.None, null, null));
    }

    [Fact]
    public async Task A_different_preferred_network_warns_before_any_session_exists_and_Stop_ends_the_attempt()
    {
        threadCredentials.IsPreferredHandler = (_, _) => Task.FromResult(ThreadPreferredMatch.NotMatched);

        var result = await Handler().StartOnboardingAsync(ThreadOffer());

        result.Should().BeNull();
        threadCredentials.IsPreferredAsked.Should().Equal(OfferedTlv);
        dialogs.Confirms.Should().ContainSingle().Which.Message.Should().NotContain("SECRET");
        api.InitiateCallCount.Should().Be(0, "nothing is created on the host for an attempt the user stopped");
        boundary.CommissionCallCount.Should().Be(0);
        threadCredentials.AddCredentialsCallCount.Should().Be(0);
    }

    [Fact]
    public async Task Continuing_after_the_warning_commissions_as_usual()
    {
        threadCredentials.IsPreferredHandler = (_, _) => Task.FromResult(ThreadPreferredMatch.NotMatched);
        dialogs.DisplayConfirmHandler = (_, _, _, _) => Task.FromResult(true);

        var result = await Handler().StartOnboardingAsync(ThreadOffer());

        result.Should().Be("sess");
        dialogs.Confirms.Should().ContainSingle();
        boundary.CommissionCallCount.Should().Be(1);
        isPreferredAskedBeforeInitiate.Should().Be(1, "the question is asked before the session is created");
    }

    [Theory]
    [InlineData(ThreadPreferredMatch.Matched)]
    [InlineData(ThreadPreferredMatch.NotFound)]
    [InlineData(ThreadPreferredMatch.Unknown)]
    public async Task Any_other_answer_proceeds_without_a_warning(ThreadPreferredMatch answer)
    {
        threadCredentials.IsPreferredHandler = (_, _) => Task.FromResult(answer);

        var result = await Handler().StartOnboardingAsync(ThreadOffer());

        result.Should().Be("sess");
        dialogs.Confirms.Should().BeEmpty();
        dialogs.Alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failing_query_proceeds_without_a_warning()
    {
        threadCredentials.IsPreferredHandler = (_, _) => throw new InvalidOperationException("no Play services");

        var result = await Handler().StartOnboardingAsync(ThreadOffer());

        result.Should().Be("sess");
        dialogs.Confirms.Should().BeEmpty();
    }

    [Fact]
    public async Task An_offer_without_a_Thread_dataset_never_asks_the_phone()
    {
        var offer = new DeviceOnboardingOfferDto("matter", Guid.NewGuid(), "Matter", new DeviceOnboardingContextDto());

        var result = await Handler().StartOnboardingAsync(offer);

        result.Should().Be("sess");
        threadCredentials.IsPreferredAsked.Should().BeEmpty();
    }
}
