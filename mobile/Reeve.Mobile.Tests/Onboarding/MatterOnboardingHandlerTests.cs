using System.Net.Http;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core;
using Reeve.Mobile.Core.Services;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

public class MatterOnboardingHandlerTests
{
    private const string HoldKey = "reeve.onboarding.matter.pending";

    private readonly FakeOnboardingApiClient _apiClient = new();
    private readonly FakeCommissioningBoundary _boundary = new();
    private readonly FakeThreadCredentialsBoundary _threadCredentials = new();
    private readonly FakeSecureTokenStorage _secureStorage = new();
    private readonly FakeDialogService _dialogService = new();

    private readonly FakeSessionService _session = new()
    {
        CurrentUser = TestData.DefaultUser with
        {
            Permissions = ["devices.view", "devices.control", MobilePermissions.DevicesOnboard],
        },
    };

    private readonly ManualClock _clock = new(DateTimeOffset.Parse("2026-07-25T10:00:00Z"));

    private MatterOnboardingHandler CreateHandler()
        => new(_apiClient, _boundary, _threadCredentials, _secureStorage, _dialogService, _session, _clock);

    private static DeviceOnboardingOfferDto Offer(Guid? pluginInstanceId = null)
        => new("matter", pluginInstanceId ?? Guid.NewGuid(), "Matter", new DeviceOnboardingContextDto());

    private static DeviceOnboardingOfferDto ThreadOffer(string tlv, string? borderAgentId, Guid? pluginInstanceId = null)
        => new(
            "matter",
            pluginInstanceId ?? Guid.NewGuid(),
            "Matter",
            new DeviceOnboardingContextDto(new DeviceOnboardingThreadDatasetDto(tlv, borderAgentId)));

    private static DeviceOnboardingSessionDto Session(
        string sessionId,
        DeviceOnboardingSessionState status,
        DeviceOnboardingFailureReasonKind failureKind = DeviceOnboardingFailureReasonKind.None,
        string? nodeId = "node-1")
        => new(
            sessionId,
            "matter",
            Guid.NewGuid(),
            status,
            status == DeviceOnboardingSessionState.Commissioning ? nodeId : null,
            failureKind,
            failureKind == DeviceOnboardingFailureReasonKind.None ? null : "reason",
            null);

    private static CommissioningMetadata Metadata(string passcode = "20202021")
        => new("192.168.1.50", 5540, passcode, 0xFFF1, 0x8000, 10);

    private static string LeftoverHoldJson(string sessionId, string passcode)
        => $$"""
             {"sessionId":"{{sessionId}}","ipAddress":"10.0.0.7","port":5540,"passcode":"{{passcode}}","vendorId":4,"productId":5,"deviceType":6}
             """;

    private static string HoldJson(
        string sessionId,
        string passcode,
        string? ownerPrincipalId = null,
        DateTimeOffset? createdAtUtc = null,
        int attempts = 0,
        DateTimeOffset? lastAttemptAtUtc = null)
        => $$"""
             {"sessionId":"{{sessionId}}","ipAddress":"10.0.0.7","port":5540,"passcode":"{{passcode}}","vendorId":4,"productId":5,"deviceType":6,"ownerPrincipalId":{{(ownerPrincipalId is null ? "null" : $"\"{ownerPrincipalId}\"")}},"createdAtUtc":{{(createdAtUtc is null ? "null" : $"\"{createdAtUtc:o}\"")}},"attempts":{{attempts}},"lastAttemptAtUtc":{{(lastAttemptAtUtc is null ? "null" : $"\"{lastAttemptAtUtc:o}\"")}}}
             """;

    private string LivePrincipalId => _session.CurrentUser!.Id.ToString();

    [Fact]
    public async Task StartOnboardingAsync_HappyPath_CompletesWithInitiateSessionAndBoundaryMetadata()
    {
        var pluginInstanceId = Guid.NewGuid();
        InitiateDeviceOnboardingRequest? initiateReq = null;
        CompleteDeviceOnboardingRequest? completeReq = null;

        _apiClient.InitiateHandler = (req, _) =>
        {
            initiateReq = req;
            return Task.FromResult(Session("sess-happy", DeviceOnboardingSessionState.Pending));
        };
        _boundary.CommissionHandler = _ =>
            Task.FromResult(new CommissioningMetadata("10.0.0.4", 5541, "11223344", 0x1234, 0x5678, 22));
        _apiClient.CompleteHandler = (req, _) =>
        {
            completeReq = req;
            return Task.FromResult(Session("sess-happy", DeviceOnboardingSessionState.Commissioning));
        };

        await CreateHandler().StartOnboardingAsync(Offer(pluginInstanceId));

        _apiClient.InitiateCallCount.Should().Be(1);
        _boundary.CommissionCallCount.Should().Be(1);
        _apiClient.CompleteCallCount.Should().Be(1);

        initiateReq.Should().NotBeNull();
        initiateReq!.Kind.Should().Be("matter");
        initiateReq.PluginInstanceId.Should().Be(pluginInstanceId);

        completeReq.Should().NotBeNull();
        completeReq!.SessionId.Should().Be("sess-happy", "complete must target the session that initiate created");
        completeReq.NetworkLocation.IpAddress.Should().Be("10.0.0.4");
        completeReq.NetworkLocation.Port.Should().Be(5541);
        completeReq.Passcode.Should().Be("11223344");
        completeReq.DeviceDescriptor.VendorId.Should().Be(0x1234);
        completeReq.DeviceDescriptor.ProductId.Should().Be(0x5678);
        completeReq.DeviceDescriptor.DeviceType.Should().Be(22);

        _dialogService.Alerts.Should().BeEmpty("the happy path surfaces no error dialog (so the passcode can't leak via one)");
    }

    [Fact]
    public async Task StartOnboardingAsync_PersistsHoldWithPasscodeBeforeComplete_ThenClearsOnSettled()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-hold", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ =>
            Task.FromResult(new CommissioningMetadata("10.0.0.9", 5540, "SECRET-PASS-9", 1, 2, 3));

        string? blobAtCompleteTime = null;
        _apiClient.CompleteHandler = async (_, ct) =>
        {
            blobAtCompleteTime = await _secureStorage.GetAsync(HoldKey, ct);
            return Session("sess-hold", DeviceOnboardingSessionState.Succeeded);
        };

        await CreateHandler().StartOnboardingAsync(Offer());

        blobAtCompleteTime.Should().NotBeNull("the metadata must be durably held before complete is attempted");
        blobAtCompleteTime!.Should().Contain("SECRET-PASS-9", "the passcode is persisted in the durable hold");
        blobAtCompleteTime.Should().Contain("sess-hold");

        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("a settled complete acks and clears the durable hold");
    }

    [Fact]
    public async Task ResumePendingAsync_WithSeededHold_CompletesHeldSession_AndClearsHold()
    {
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-killed", "held-pass"));

        CompleteDeviceOnboardingRequest? completeReq = null;
        _apiClient.CompleteHandler = (req, _) =>
        {
            completeReq = req;
            return Task.FromResult(Session("sess-killed", DeviceOnboardingSessionState.Succeeded));
        };

        await CreateHandler().ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(1);
        completeReq.Should().NotBeNull();
        completeReq!.SessionId.Should().Be("sess-killed");
        completeReq.Passcode.Should().Be("held-pass", "the held (secret) passcode is replayed on resume");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull();
    }

    [Fact]
    public async Task ResumePendingAsync_WithNoHold_DoesNothing()
    {
        var act = async () => await CreateHandler().ResumePendingAsync();

        await act.Should().NotThrowAsync();
        _apiClient.CompleteCallCount.Should().Be(0);
    }

    [Fact]
    public async Task ResumePendingAsync_WhenCompleteThrowsTransient_DoesNotThrow_AndKeepsHold()
    {
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-keep", "keep-pass"));
        _apiClient.CompleteHandler = (_, _) => throw new HttpRequestException("still offline");

        var act = async () => await CreateHandler().ResumePendingAsync();

        await act.Should().NotThrowAsync();
        (await _secureStorage.GetAsync(HoldKey)).Should().NotBeNull("a failed best-effort resume keeps the hold for the next launch");
    }

    [Fact]
    public async Task StartOnboardingAsync_FlushesPreviouslyHeldMetadata_BeforeStartingNewSession()
    {
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-old", "old-pass"));

        var completedSessions = new List<string>();
        _apiClient.CompleteHandler = (req, _) =>
        {
            completedSessions.Add(req.SessionId);
            return Task.FromResult(Session(req.SessionId, DeviceOnboardingSessionState.Succeeded));
        };
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-new", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());

        await CreateHandler().StartOnboardingAsync(Offer());

        completedSessions.Should().Equal("sess-old", "sess-new");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull();
    }

    [Fact]
    public async Task ResumePendingAsync_WhenCompleteFailsUnrecoverably_DropsTheDeadHold()
    {
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-gone", "gone-pass"));
        _apiClient.CompleteHandler = (_, _) => throw new ApiException(404, "session not found");

        await CreateHandler().ResumePendingAsync();

        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("an un-completable session's hold must be dropped so it can't wedge onboarding forever");
    }

    [Fact]
    public async Task StartOnboardingAsync_AfterAnUnrecoverablePriorHold_DropsItAndProceeds()
    {
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-stuck", "stuck-pass"));
        _apiClient.CompleteHandler = (req, _) => req.SessionId == "sess-stuck"
            ? throw new ApiException(404, "session not found")
            : Task.FromResult(Session(req.SessionId, DeviceOnboardingSessionState.Succeeded));
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-new", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());

        var result = await CreateHandler().StartOnboardingAsync(Offer());

        result.Should().Be("sess-new", "the dead prior hold is dropped, so the new onboard is free to proceed");
        _apiClient.InitiateCallCount.Should().Be(1);
        _boundary.CommissionCallCount.Should().Be(1);
        _dialogService.Alerts.Should().BeEmpty("no block dialog once the dead hold is cleared");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull();
    }

    [Fact]
    public async Task StartOnboardingAsync_WhenPriorHoldCouldNotBeFlushed_RefusesAndPreservesIt()
    {
        var priorHold = LeftoverHoldJson("sess-stuck", "stuck-pass");
        await _secureStorage.SetAsync(HoldKey, priorHold);
        _apiClient.CompleteHandler = (_, _) => throw new HttpRequestException("transient network fault");
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());

        var result = await CreateHandler().StartOnboardingAsync(Offer());

        result.Should().BeNull("a second onboard must not start while a prior device is unsettled");
        _apiClient.InitiateCallCount.Should().Be(0, "the new device's session must not be created");
        _boundary.CommissionCallCount.Should().Be(0, "the new device must not be commissioned into a slot that would clobber the prior hold");
        _dialogService.Alerts.Should().ContainSingle().Which.Title.Should().Be("Finish the previous device");

        var preserved = await _secureStorage.GetAsync(HoldKey);
        preserved.Should().NotBeNull("the prior device's hold must be preserved for its own retry");
        preserved!.Should().Contain("sess-stuck", "the prior device's session must be preserved intact");
        preserved.Should().Contain("stuck-pass", "…including its SECRET passcode — nothing may be lost here");
        preserved.Should().Contain(
            "\"attempts\":1",
            "the keep is COUNTED, so a fault that never clears cannot hold this slot — and the add flow — "
            + "hostage forever");
    }

    [Fact]
    public async Task StartOnboardingAsync_CompleteFailedRetryable_RecompletesSameSession_ThenClearsHold()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-retry", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());

        var completedSessionIds = new List<string>();
        var call = 0;
        _apiClient.CompleteHandler = (req, _) =>
        {
            completedSessionIds.Add(req.SessionId);
            call++;
            return call == 1
                ? Task.FromResult(Session("sess-retry", DeviceOnboardingSessionState.Failed, DeviceOnboardingFailureReasonKind.Retryable))
                : Task.FromResult(Session("sess-retry", DeviceOnboardingSessionState.Commissioning));
        };

        await CreateHandler().StartOnboardingAsync(Offer());

        _apiClient.InitiateCallCount.Should().Be(1, "a retryable complete re-completes in place — it must NOT re-initiate");
        _apiClient.CompleteCallCount.Should().BeGreaterThanOrEqualTo(2);
        completedSessionIds.Should().NotBeEmpty().And.OnlyContain(id => id == "sess-retry", "every re-complete targets the SAME sessionId");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("a follow-up success settles and clears the hold");
    }

    [Fact]
    public async Task StartOnboardingAsync_CompleteFailedTerminal_DoesNotRetry_AndClearsHold()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-term", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) =>
            Task.FromResult(Session("sess-term", DeviceOnboardingSessionState.Failed, DeviceOnboardingFailureReasonKind.Terminal));

        await CreateHandler().StartOnboardingAsync(Offer());

        _apiClient.CompleteCallCount.Should().Be(1, "a terminal failure must NOT be retried");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("a terminal (settled) outcome clears the hold");
    }

    [Fact]
    public async Task StartOnboardingAsync_CompleteAlwaysRetryable_StopsAtBoundedAttempts_AndKeepsTheHoldForAResume()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-exhaust", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata("SECRET-EXHAUST"));
        _apiClient.CompleteHandler = (_, _) =>
            Task.FromResult(Session("sess-exhaust", DeviceOnboardingSessionState.Failed, DeviceOnboardingFailureReasonKind.Retryable));

        await CreateHandler().StartOnboardingAsync(Offer());

        _apiClient.CompleteCallCount.Should().Be(3, "in-place re-complete is bounded to 3 attempts");
        var hold = await _secureStorage.GetAsync(HoldKey);
        hold.Should().NotBeNull("a retryable failure is not an answer that can never change, so the passcode stays held");
        hold!.Should().Contain("SECRET-EXHAUST").And.Contain("\"attempts\":1", "the kept relay counts towards the hold's bound");
    }

    [Fact]
    public async Task StartOnboardingAsync_RetryableCompletes_AreSpacedOnTheClock()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-spaced", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        var attemptTimes = new List<DateTimeOffset>();
        _apiClient.CompleteHandler = (_, _) =>
        {
            attemptTimes.Add(_clock.GetUtcNow());
            return Task.FromResult(Session("sess-spaced", DeviceOnboardingSessionState.Failed, DeviceOnboardingFailureReasonKind.Retryable));
        };

        await CreateHandler().StartOnboardingAsync(Offer());

        attemptTimes.Should().HaveCount(3);
        attemptTimes.Zip(attemptTimes.Skip(1), (earlier, later) => later - earlier)
            .Should().NotBeEmpty().And.OnlyContain(gap => gap >= TimeSpan.FromSeconds(1),
                "a plugin restart lasts seconds, so back-to-back re-completes would all land inside it");
    }

    [Fact]
    public async Task ResumePendingAsync_WhenTheSessionStaysRetryable_KeepsTheHold_UntilTheAttemptBound()
    {
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-blip", "blip-secret", ownerPrincipalId: LivePrincipalId, createdAtUtc: _clock.GetUtcNow()));
        _apiClient.CompleteHandler = (_, _) =>
            Task.FromResult(Session("sess-blip", DeviceOnboardingSessionState.Failed, DeviceOnboardingFailureReasonKind.Retryable));
        var handler = CreateHandler();

        await handler.ResumePendingAsync();

        (await _secureStorage.GetAsync(HoldKey)).Should().Contain("blip-secret", "a retryable failure leaves the hold to re-complete from");

        for (var sweep = 0; sweep < 3; sweep++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await handler.ResumePendingAsync();
        }

        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("the attempt bound still ends a session that never recovers");
    }

    [Fact]
    public async Task ResumePendingAsync_WhenTheSessionStaysRetryable_CompletesOnceWithoutWaiting()
    {
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-resume", "resume-secret", ownerPrincipalId: LivePrincipalId, createdAtUtc: _clock.GetUtcNow()));
        _apiClient.CompleteHandler = (_, _) =>
            Task.FromResult(Session("sess-resume", DeviceOnboardingSessionState.Failed, DeviceOnboardingFailureReasonKind.Retryable));
        var startedAt = _clock.GetUtcNow();

        await CreateHandler().ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(1, "each resume is one attempt against the hold's own bound");
        _clock.GetUtcNow().Should().Be(startedAt, "app resume and the Home and Devices loads await the resume, so it must not back off");
    }

    [Fact]
    public async Task ResumePendingAsync_RightAfterAKeptAttempt_WaitsForTheResumeInterval()
    {
        var keptAt = _clock.GetUtcNow();
        var held = HoldJson("sess-soon", "soon-secret", ownerPrincipalId: LivePrincipalId, createdAtUtc: keptAt, attempts: 1, lastAttemptAtUtc: keptAt);
        await _secureStorage.SetAsync(HoldKey, held);
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-soon", DeviceOnboardingSessionState.Succeeded));
        var handler = CreateHandler();
        _clock.Advance(TimeSpan.FromSeconds(5));

        await handler.ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(0, "a resume seconds after the last attempt would spend the hold inside the same outage");
        (await _secureStorage.GetAsync(HoldKey)).Should().Be(held);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await handler.ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(1);
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull();
    }

    [Fact]
    public async Task ResumePendingAsync_TwoTriggersOfOneAppResume_SpendOneAttempt()
    {
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-burst", "burst-secret", ownerPrincipalId: LivePrincipalId, createdAtUtc: _clock.GetUtcNow(), attempts: 1));
        _apiClient.CompleteHandler = (_, _) =>
            Task.FromResult(Session("sess-burst", DeviceOnboardingSessionState.Failed, DeviceOnboardingFailureReasonKind.Retryable));
        var handler = CreateHandler();

        await handler.ResumePendingAsync();
        _clock.Advance(TimeSpan.FromSeconds(2));
        await handler.ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(1);
        (await _secureStorage.GetAsync(HoldKey)).Should().Contain("\"attempts\":2", "one attempt is left for after the outage");
    }

    [Fact]
    public async Task StartOnboardingAsync_HappyPath_ReturnsInitiateSessionId()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-return", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-return", DeviceOnboardingSessionState.Commissioning));

        var sessionId = await CreateHandler().StartOnboardingAsync(Offer());

        sessionId.Should().Be("sess-return", "the caller polls the session created by initiate");
    }

    [Fact]
    public async Task StartOnboardingAsync_CommissioningUnavailable_ReturnsNull()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-none", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => throw new CommissioningUnavailableException("Matter setup needs Google Play services.");

        var sessionId = await CreateHandler().StartOnboardingAsync(Offer());

        sessionId.Should().BeNull("a surfaced unavailable outcome did not start onboarding — there is nothing to poll");
    }

    [Fact]
    public async Task StartOnboardingAsync_CommissioningUnavailable_ShowsMessage_NeverCompletes_NoHold()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-gms", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => throw new CommissioningUnavailableException("Matter setup needs Google Play services.");

        await CreateHandler().StartOnboardingAsync(Offer());

        _dialogService.Alerts.Should().ContainSingle();
        _dialogService.Alerts.Single().Message.Should().Be("Matter setup needs Google Play services.");
        _apiClient.CompleteCallCount.Should().Be(0, "no complete when the OS commissioner is unavailable");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("no metadata ⇒ no durable hold");
    }

    [Fact]
    public async Task StartOnboardingAsync_CommissioningThrowsUnexpected_ShowsGenericMessage_NeverCompletes()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-boom", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => throw new InvalidOperationException("device walked away");

        await CreateHandler().StartOnboardingAsync(Offer());

        _dialogService.Alerts.Should().ContainSingle();
        _dialogService.Alerts.Single().Title.Should().Be("Commissioning failed");
        _apiClient.CompleteCallCount.Should().Be(0);
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull();
    }

    [Fact]
    public async Task StartOnboardingAsync_CommissioningSheetDismissed_CancelsTheSession_ReturnsNoSession_NoDialog()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-cancel", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => throw new OperationCanceledException();

        var sessionId = await CreateHandler().StartOnboardingAsync(Offer());

        sessionId.Should().BeNull("backing out of the phone's setup sheet ends the attempt quietly");
        _apiClient.CancelledSessionIds.Should().ContainSingle().Which.Should().Be("sess-cancel");
        _dialogService.Alerts.Should().BeEmpty();
        _apiClient.CompleteCallCount.Should().Be(0);
    }

    [Fact]
    public async Task StartOnboardingAsync_ThreadOffer_RegistersMeshOnce_BeforeCommission()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-thread", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ =>
        {
            _threadCredentials.AddCredentialsCallCount.Should().Be(1, "the mesh must be registered BEFORE the OS commissioner runs");
            return Task.FromResult(Metadata());
        };
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-thread", DeviceOnboardingSessionState.Commissioning));

        await CreateHandler().StartOnboardingAsync(ThreadOffer("0e08000030002021abcd", "AA11BB22"));

        _threadCredentials.AddCredentialsCallCount.Should().Be(1);
        _threadCredentials.BorderAgentId.Should().Be("AA11BB22");
        _threadCredentials.OperationalDatasetTlv.Should().Be("0e08000030002021abcd", "the exact Thread dataset TLV is offered to the OS store");
        _boundary.CommissionCallCount.Should().Be(1);
        _apiClient.CompleteCallCount.Should().Be(1);
    }

    [Fact]
    public async Task StartOnboardingAsync_NonThreadOffer_DoesNotRegisterMesh()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-plain", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-plain", DeviceOnboardingSessionState.Commissioning));

        await CreateHandler().StartOnboardingAsync(Offer());

        _threadCredentials.AddCredentialsCallCount.Should().Be(0, "no Thread dataset ⇒ no mesh registration");
        _boundary.CommissionCallCount.Should().Be(1);
        _apiClient.CompleteCallCount.Should().Be(1);
    }

    [Fact]
    public async Task StartOnboardingAsync_ThreadRegistrationThrows_StillCommissionsAndCompletes()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-besteffort", DeviceOnboardingSessionState.Pending));
        _threadCredentials.AddCredentialsHandler = (_, _, _) => throw new InvalidOperationException("no border router reachable");
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-besteffort", DeviceOnboardingSessionState.Commissioning));

        var act = async () => await CreateHandler().StartOnboardingAsync(ThreadOffer("0e0800003000abcd", "CAFEBABE"));

        await act.Should().NotThrowAsync("mesh registration is best-effort — a failure must never abort onboarding");
        _threadCredentials.AddCredentialsCallCount.Should().Be(1);
        _boundary.CommissionCallCount.Should().Be(1, "commissioning proceeds even when the mesh offer failed");
        _apiClient.CompleteCallCount.Should().Be(1);
    }

    [Fact]
    public async Task StartOnboardingAsync_ThreadRegistrationCancelled_Propagates_NoCommission_NoComplete()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-thread-cancel", DeviceOnboardingSessionState.Pending));
        _threadCredentials.AddCredentialsHandler = (_, _, _) => throw new OperationCanceledException();
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-thread-cancel", DeviceOnboardingSessionState.Commissioning));

        var act = async () => await CreateHandler().StartOnboardingAsync(ThreadOffer("0e0800003000abcd", "CAFEBABE"));

        await act.Should().ThrowAsync<OperationCanceledException>("a cancel on the Thread path must propagate, not be swallowed as a best-effort failure");
        _boundary.CommissionCallCount.Should().Be(0, "a propagating cancel aborts BEFORE the OS commissioner runs");
        _apiClient.CompleteCallCount.Should().Be(0, "an aborted onboarding never completes");
        _dialogService.Alerts.Should().BeEmpty("cancellation is not an error — it surfaces no dialog (so the passcode can't leak via one)");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task StartOnboardingAsync_ThreadOfferWithoutBorderAgentId_DoesNotRegisterMesh(string? borderAgentId)
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-noba", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-noba", DeviceOnboardingSessionState.Commissioning));

        await CreateHandler().StartOnboardingAsync(ThreadOffer("0e0800003000abcd", borderAgentId));

        _threadCredentials.AddCredentialsCallCount.Should().Be(0, "no border-agent id ⇒ no target border router ⇒ no registration");
        _boundary.CommissionCallCount.Should().Be(1);
        _apiClient.CompleteCallCount.Should().Be(1);
    }

    [Fact]
    public void Registry_ResolvesMatterHandler_CaseInsensitive()
    {
        var handler = CreateHandler();
        var registry = new OnboardingHandlerRegistry([handler]);

        registry.Resolve("matter").Should().BeSameAs(handler);
        registry.Resolve("MATTER").Should().BeSameAs(handler);
    }

    [Fact]
    public async Task CompleteReturningCancelled_DoesNotReAttempt_AndSettlesTheHold()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-cancelled", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-cancelled", DeviceOnboardingSessionState.Cancelled));

        var sessionId = await CreateHandler().StartOnboardingAsync(Offer());

        sessionId.Should().Be("sess-cancelled");
        _apiClient.CompleteCallCount.Should().Be(1, "a cancelled session is terminal — the retryable loop must not re-complete it");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("a settled outcome drops the durable hold");
    }

    [Fact]
    public async Task ResumePendingAsync_AgainstACancelledSession_DoesNotResurrectIt_AndReleasesTheHold()
    {
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-cancelled", "20202021"));
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-cancelled", DeviceOnboardingSessionState.Cancelled));

        await CreateHandler().ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(1, "exactly one idempotent relay — never a re-attempt loop");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull(
            "the hold must be released, or the single hold slot blocks every future onboard forever");
    }

    [Fact]
    public async Task ResumePendingAsync_WhenCompleteIsRefusedWith409_DropsTheDeadHold()
    {
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-refused", "20202021"));
        _apiClient.CompleteHandler = (_, _) => throw new ApiException(409, "conflict");

        await CreateHandler().ResumePendingAsync();

        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("409 is unrecoverable — the hold is dropped, not kept");
    }

    [Fact]
    public async Task StartOnboardingAsync_CancelledDuringCommissioning_CancelsTheServerSession_AndRethrows()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-stop", DeviceOnboardingSessionState.Pending));
        using var stop = new CancellationTokenSource();
        _boundary.CommissionHandler = _ =>
        {
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            return Task.FromResult(Metadata());
        };

        var act = async () => await CreateHandler().StartOnboardingAsync(Offer(), stop.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("a user cancel must propagate, not become a failure");
        _apiClient.CancelledSessionIds.Should().ContainSingle().Which.Should().Be("sess-stop");
        _apiClient.CompleteCallCount.Should().Be(0, "nothing was committed — complete must never run");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("no metadata was produced, so no hold exists");
        _dialogService.Alerts.Should().BeEmpty("a user-initiated stop is silent");
    }

    [Fact]
    public async Task StartOnboardingAsync_TheRelayPastTheHandoff_DoesNotObserveTheCallersToken()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-leave", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        using var leave = new CancellationTokenSource();
        var relaySawTheAbort = (bool?)null;
        var relayTokenIsCancellable = (bool?)null;
        _apiClient.CompleteHandler = (_, ct) =>
        {
            leave.Cancel();
            relaySawTheAbort = ct.IsCancellationRequested;
            relayTokenIsCancellable = ct.CanBeCanceled;
            return Task.FromResult(Session("sess-leave", DeviceOnboardingSessionState.Commissioning));
        };

        var sessionId = await CreateHandler().StartOnboardingAsync(Offer(), leave.Token);

        relaySawTheAbort.Should().BeFalse(
            "leaving step 3 must not abort the request that DOES the finishing — the wizard told the user it would "
            + "finish on its own, and the backend refuses a cancel from `commissioning` anyway");
        relayTokenIsCancellable.Should().BeFalse(
            "and not merely un-fired: the relay runs under a token nobody can fire, so no future caller of this "
            + "handler can re-open the hole by cancelling at a moment the phone has no say over");
        sessionId.Should().Be("sess-leave", "the relay ran to completion, so the caller still gets its session id");
        _apiClient.CancelledSessionIds.Should().BeEmpty("nothing was stopped, so nothing may be cancelled server-side");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull(
            "a SETTLED relay still acks its own hold — un-cancellably, or the next add would be refused at step 1b "
            + "behind a hold whose complete had already succeeded");
    }

    [Fact]
    public async Task StartOnboardingAsync_UnwoundAfterTheHandoff_KeepsTheHold_AndDoesNotCancelTheSession()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-mid-complete", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata("SECRET-PASS-27"));
        using var leave = new CancellationTokenSource();
        _apiClient.CompleteHandler = (_, _) =>
        {
            leave.Cancel();
            throw new TaskCanceledException("the request timed out");
        };

        var act = async () => await CreateHandler().StartOnboardingAsync(Offer(), leave.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("the cancellation still propagates to the caller");
        _apiClient.CancelledSessionIds.Should().BeEmpty(
            "cancelling here strands the row in `commissioning` for the sweep to fail, on behalf of a user who never "
            + "asked to stop — the phase past the hand-off is not stoppable at all");
        var hold = await _secureStorage.GetAsync(HoldKey);
        hold.Should().NotBeNull(
            "the hold is the ONLY recovery for the Failed(Retryable) session the server-side sweep will leave behind"
            + ": dropping it loses a device that has already joined the fabric, permanently and silently");
        hold!.Should().Contain("SECRET-PASS-27", "and it must still carry the passcode the re-complete needs");
        _dialogService.Alerts.Should().BeEmpty("nothing here raises a dialog");
    }

    [Fact]
    public async Task StartOnboardingAsync_ACancelDuringTheHoldWrite_DoesNotStopTheRelay_NorCancelTheSession()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-mid-hold", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata("SECRET-PASS-A8"));
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-mid-hold", DeviceOnboardingSessionState.Commissioning));

        using var stop = new CancellationTokenSource();
        var writeTokenIsCancellable = (bool?)null;
        _secureStorage.SetHandler = (_, _, ct) =>
        {
            writeTokenIsCancellable = ct.CanBeCanceled;
            stop.Cancel();
            return Task.CompletedTask;
        };

        var sessionId = await CreateHandler().StartOnboardingAsync(Offer(), stop.Token);

        writeTokenIsCancellable.Should().BeFalse(
            "the hold write sits PAST the fabric line, so it is device-scoped: no screen event may abort the one "
            + "write that lets the recovery sweep recover a device which has already joined");
        sessionId.Should().Be("sess-mid-hold", "the flow ran to completion — nothing here is stoppable");
        _apiClient.CompleteCallCount.Should().Be(1, "the relay must still happen: the device is on the fabric");
        _apiClient.CancelledSessionIds.Should().BeEmpty(
            "cancelling a row whose device has joined strands it in `commissioning` on behalf of a user who was told "
            + "the setup would finish on its own");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("and the settled relay acks its own hold");
    }

    [Fact]
    public async Task StartOnboardingAsync_WhenTheHoldWriteFaults_StillRelays_AndLeavesNoHoldBehind()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-nostore", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata("SECRET-PASS-C10"));
        _secureStorage.SetHandler = (_, _, _) => throw new InvalidOperationException("keystore unavailable");

        CompleteDeviceOnboardingRequest? relayed = null;
        _apiClient.CompleteHandler = (req, _) =>
        {
            relayed = req;
            return Task.FromResult(Session("sess-nostore", DeviceOnboardingSessionState.Commissioning));
        };

        var sessionId = await CreateHandler().StartOnboardingAsync(Offer());

        sessionId.Should().Be("sess-nostore", "a device that has joined the fabric is never abandoned over storage");
        _apiClient.CompleteCallCount.Should().Be(1, "the relay uses the IN-MEMORY metadata — the write is insurance");
        relayed!.Passcode.Should().Be("SECRET-PASS-C10");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("nothing was persisted, so nothing is left behind");
        _dialogService.Alerts.Should().BeEmpty("a degraded write is not a user-facing failure");
    }

    [Fact]
    public async Task StartOnboardingAsync_TheHoldWriteSwallow_DoesNotSwallowCancellation()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-oce-write", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _secureStorage.SetHandler = (_, _, _) => throw new OperationCanceledException();

        var act = async () => await CreateHandler().StartOnboardingAsync(Offer());

        await act.Should().ThrowAsync<OperationCanceledException>(
            "an OperationCanceledException is not a storage fault and must not be swallowed as one");
        _apiClient.CancelledSessionIds.Should().BeEmpty(
            "…and past the fabric line it is not an abort this handler may act on either: the row is left "
            + "for the server to settle, and no hold is destroyed");
    }

    [Fact]
    public async Task StartOnboardingAsync_CancelledDuringThreadRegistration_CancelsTheServerSession()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-mid-thread", DeviceOnboardingSessionState.Pending));
        _threadCredentials.AddCredentialsHandler = (_, _, _) => throw new OperationCanceledException();
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());

        var act = async () => await CreateHandler().StartOnboardingAsync(ThreadOffer("0e0800003000abcd", "CAFEBABE"));

        await act.Should().ThrowAsync<OperationCanceledException>();
        _apiClient.CancelledSessionIds.Should().ContainSingle().Which.Should().Be(
            "sess-mid-thread",
            "initiate already created the session — an abort in ANY later phase must close it out");
        _boundary.CommissionCallCount.Should().Be(0);
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull();
    }

    [Fact]
    public async Task StartOnboardingAsync_WhenCompleteThrowsTransient_DoesNotCancelTheSession_AndKeepsTheHold()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-transient", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) => throw new HttpRequestException("network dropped mid-relay");

        var act = async () => await CreateHandler().StartOnboardingAsync(Offer());

        await act.Should().ThrowAsync<HttpRequestException>("a transient fault is not a user abort — it surfaces");
        _apiClient.CancelledSessionIds.Should().BeEmpty("a network fault must not cancel a session the user never stopped");
        (await _secureStorage.GetAsync(HoldKey)).Should().NotBeNull(
            "the hold survives a transient fault so the next launch can retry the un-acked complete");
    }

    [Fact]
    public async Task StartOnboardingAsync_CancelledDuringCommissioning_StillRethrows_WhenTheCloseOutFails()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-stop", DeviceOnboardingSessionState.Pending));
        _apiClient.CancelHandler = (_, _) => throw new ApiException(409, "conflict");
        using var stop = new CancellationTokenSource();
        _boundary.CommissionHandler = _ =>
        {
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            return Task.FromResult(Metadata());
        };

        var act = async () => await CreateHandler().StartOnboardingAsync(Offer(), stop.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _dialogService.Alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task StartOnboardingAsync_ReportsTheSessionBeforeCommissioning_AndTheHandoffBeforeComplete()
    {
        var reported = new List<OnboardingHandlerProgress>();
        var progress = new RecordingProgress(reported);
        var phasesAtCommission = 0;
        var phasesAtComplete = 0;

        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-phases", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ =>
        {
            phasesAtCommission = reported.Count;
            return Task.FromResult(Metadata());
        };
        _apiClient.CompleteHandler = (_, _) =>
        {
            phasesAtComplete = reported.Count;
            return Task.FromResult(Session("sess-phases", DeviceOnboardingSessionState.Commissioning));
        };

        await CreateHandler().StartOnboardingAsync(Offer(), CancellationToken.None, progress);

        reported.Select(p => p.Phase).Should().Equal(
            [OnboardingHandlerPhase.SessionCreated, OnboardingHandlerPhase.HandingOffToServer]);
        reported.Should().NotBeEmpty().And.OnlyContain(p => p.SessionId == "sess-phases", "both signals name the authoritative session");

        phasesAtCommission.Should().Be(
            1,
            "the id must be published as soon as initiate returns — while the row is still pending and a cancel "
            + "would actually be accepted, not once the OS commissioner has finished");
        phasesAtComplete.Should().Be(
            2,
            "the hand-off is announced BEFORE complete is dispatched; announcing it after would leave the caller "
            + "showing the stoppable step for the whole server-side commission");
    }

    [Fact]
    public async Task StartOnboardingAsync_WithoutAProgressSink_StillCompletesNormally()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-noprogress", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-noprogress", DeviceOnboardingSessionState.Commissioning));

        var sessionId = await CreateHandler().StartOnboardingAsync(Offer());

        sessionId.Should().Be("sess-noprogress");
        _apiClient.CompleteCallCount.Should().Be(1);
    }

    [Fact]
    public async Task ResumePendingAsync_WhenCompleteIsRefusedWith403_DropsTheDeadHold()
    {
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-forbidden", "20202021"));
        _apiClient.CompleteHandler = (_, _) => throw new ApiException(403, "Forbidden");

        await CreateHandler().ResumePendingAsync();

        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull(
            "a definitive refusal can never succeed on retry: keeping it retains the secret forever and wedges "
            + "every future add behind step 1b");
    }

    [Fact]
    public async Task ResumePendingAsync_WhenTheSignedInPrincipalMayNotOnboard_NeverTransmitsTheSecret()
    {
        _session.CurrentUser = TestData.DefaultUser;
        var hold = LeftoverHoldJson("sess-noperm", "20202021");
        await _secureStorage.SetAsync(HoldKey, hold);
        _apiClient.CompleteHandler = (_, _) => throw new ApiException(403, "Forbidden");

        await CreateHandler().ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(0, "the SECRET passcode must not be sent on a request that cannot be authorized");
        var kept = await _secureStorage.GetAsync(HoldKey);
        kept.Should().NotBeNull("the hold is kept — the bound, not this arm, is what ends it");
        kept!.Should().Contain("sess-noperm").And.Contain("20202021", "nothing about the held device is lost here");
        kept.Should().Contain("createdAtUtc\":\"2026-07-25T10:00:00", "but it is stamped, so the age bound WILL end it");
    }

    [Fact]
    public async Task ResumePendingAsync_AnUnstampedHoldThatIsOnlyEverSkipped_IsStillEndedByItsAge()
    {
        _session.CurrentUser = TestData.DefaultUser;
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-held", "held-pass"));
        var handler = CreateHandler();

        await handler.ResumePendingAsync();
        (await _secureStorage.GetAsync(HoldKey)).Should().NotBeNull("the first sweep only stamps it — nothing is lost yet");

        _clock.Advance(TimeSpan.FromMinutes(16));
        await handler.ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(0, "a principal who may not onboard never transmits the secret");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull(
            "an un-relayable hold must not keep the passcode — or the single slot — forever");
    }

    [Fact]
    public async Task StartOnboardingAsync_WhenCompleteIsRefusedWith403_ReleasesTheHold_AndTheNextAddStillWorks()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-403", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (_, _) => throw new ApiException(403, "Forbidden");
        var handler = CreateHandler();

        var act = async () => await handler.StartOnboardingAsync(Offer());

        (await act.Should().ThrowAsync<ApiException>("the refusal is the caller's to render as NotAllowed"))
            .Which.StatusCode.Should().Be(403);
        _apiClient.CancelledSessionIds.Should().BeEmpty("a refusal is not a user abort — the session is not cancelled");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull(
            "a hold that can never be completed must not wedge step 1b, and must not leave the passcode behind");

        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-after", DeviceOnboardingSessionState.Pending));
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-after", DeviceOnboardingSessionState.Commissioning));

        var second = await handler.StartOnboardingAsync(Offer());

        second.Should().Be("sess-after", "the next add must proceed rather than be refused forever");
        _dialogService.Alerts.Should().BeEmpty("no 'Finish the previous device' block — the dead hold was released");
    }

    [Fact]
    public async Task ResumePendingAsync_WhenTheHoldBelongsToADifferentPrincipal_DropsItWithoutRelayingIt()
    {
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-user-a", "a-secret", ownerPrincipalId: Guid.NewGuid().ToString(), createdAtUtc: _clock.GetUtcNow()));

        await CreateHandler().ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(0, "another principal's passcode is never replayed on this session's cookie");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull(
            "nor may it sit there refusing this principal's adds for a device they never added (step 1b)");
    }

    [Fact]
    public async Task ResumePendingAsync_InAColdProcess_ResolvesTheSessionBeforeRelayingTheHold()
    {
        var signedIn = _session.CurrentUser;
        _session.CurrentUser = null;
        _session.IsAuthenticated = false;
        var relaysWhenSessionResolved = -1;
        _session.OnInitialize = () =>
        {
            relaysWhenSessionResolved = _apiClient.CompleteCallCount;
            _session.CurrentUser = signedIn;
            _session.IsAuthenticated = true;
        };
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-cold", "cold-secret", ownerPrincipalId: signedIn!.Id.ToString(), createdAtUtc: _clock.GetUtcNow()));
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-cold", DeviceOnboardingSessionState.Succeeded));

        await CreateHandler().ResumePendingAsync();

        relaysWhenSessionResolved.Should().Be(0);
        _apiClient.CompleteCallCount.Should().Be(1);
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull();
    }

    [Theory]
    [InlineData(20, 0)]
    [InlineData(0, 3)]
    public async Task ResumePendingAsync_WhenNoSessionResolves_StillPurgesAnExpiredOrExhaustedHold(int ageMinutes, int attempts)
    {
        _session.CurrentUser = null;
        _session.IsAuthenticated = false;
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-dead", "dead-secret", ownerPrincipalId: Guid.NewGuid().ToString(), createdAtUtc: _clock.GetUtcNow(), attempts: attempts));
        _clock.Advance(TimeSpan.FromMinutes(ageMinutes));

        await CreateHandler().ResumePendingAsync();

        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("a passcode past its window or its attempts is useless and must not stay stored");
        _apiClient.CompleteCallCount.Should().Be(0);
    }

    [Fact]
    public async Task ResumePendingAsync_WhenNoSessionResolves_KeepsTheHoldUntouchedAndRelaysNothing()
    {
        _session.CurrentUser = null;
        _session.IsAuthenticated = false;
        var held = HoldJson("sess-cold", "cold-secret", ownerPrincipalId: Guid.NewGuid().ToString(), createdAtUtc: _clock.GetUtcNow());
        await _secureStorage.SetAsync(HoldKey, held);

        await CreateHandler().ResumePendingAsync();

        _session.InitializeCalls.Should().Be(1);
        _apiClient.CompleteCallCount.Should().Be(0);
        (await _secureStorage.GetAsync(HoldKey)).Should().Be(held);
    }

    [Fact]
    public async Task StartOnboardingAsync_StampsTheHoldWithTheSignedInPrincipal()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-owner", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        string? blobAtCompleteTime = null;
        _apiClient.CompleteHandler = async (_, ct) =>
        {
            blobAtCompleteTime = await _secureStorage.GetAsync(HoldKey, ct);
            return Session("sess-owner", DeviceOnboardingSessionState.Commissioning);
        };

        await CreateHandler().StartOnboardingAsync(Offer());

        blobAtCompleteTime.Should().NotBeNull();
        blobAtCompleteTime!.Should().Contain(LivePrincipalId, "the hold names its owner so it is never replayed on another principal's cookie");
    }

    [Fact]
    public async Task ResumePendingAsync_WhenTheSameTransientFaultRepeats_DropsTheHoldAtTheBound()
    {
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-wedged", "20202021"));
        _apiClient.CompleteHandler = (_, _) => throw new ApiException(500, "The server returned an empty response.");
        var handler = CreateHandler();

        for (var sweep = 0; sweep < 4; sweep++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await handler.ResumePendingAsync();
        }

        _apiClient.CompleteCallCount.Should().Be(3, "the relay is bounded — a fault that never clears is not retried forever");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull(
            "an unrelayable hold must stop occupying the single slot, or step 1b refuses every add forever under "
            + "copy that promises 'try again in a moment'");
    }

    [Fact]
    public async Task ResumePendingAsync_WhenTheHoldOutlivedItsCommissioningWindow_DropsItUntransmitted()
    {
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-stale", "20202021", ownerPrincipalId: LivePrincipalId, createdAtUtc: _clock.GetUtcNow()));

        _clock.Advance(TimeSpan.FromMinutes(16));
        await CreateHandler().ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(0, "a passcode past its window cannot commission anything — do not send it");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("and it must not be retained beyond that window");
    }

    [Fact]
    public async Task StartOnboardingAsync_WithAnExpiredHold_ProceedsInsteadOfRefusing()
    {
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-expired", "20202021", ownerPrincipalId: LivePrincipalId, createdAtUtc: _clock.GetUtcNow()));
        _clock.Advance(TimeSpan.FromMinutes(20));
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-fresh", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
        _apiClient.CompleteHandler = (req, _) => Task.FromResult(Session(req.SessionId, DeviceOnboardingSessionState.Commissioning));

        var result = await CreateHandler().StartOnboardingAsync(Offer());

        result.Should().Be("sess-fresh");
        _dialogService.Alerts.Should().BeEmpty("an expired hold is not an unsettled device — it must not refuse the add");
        _apiClient.CompleteCallCount.Should().Be(1, "only the NEW session is completed; the stale passcode is never sent");
    }

    [Fact]
    public async Task ResumePendingAsync_WhileAnOnboardOwnsTheSlot_NeitherRelaysNorTouchesTheHold()
    {
        var handler = CreateHandler();
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-race", DeviceOnboardingSessionState.Pending));
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());

        var completesSeenInsideTheRelay = 0;
        var relays = 0;
        string? holdDuringTheSweep = null;
        _apiClient.CompleteHandler = async (_, cancellationToken) =>
        {
            if (relays++ == 0)
            {
                await handler.ResumePendingAsync(CancellationToken.None);
                completesSeenInsideTheRelay = _apiClient.CompleteCallCount;
                holdDuringTheSweep = await _secureStorage.GetAsync(HoldKey, cancellationToken);
            }

            return Session("sess-race", DeviceOnboardingSessionState.Commissioning);
        };

        var sessionId = await handler.StartOnboardingAsync(Offer());

        sessionId.Should().Be("sess-race");
        completesSeenInsideTheRelay.Should().Be(
            1,
            "the sweep must NOT fire a second complete for a session the primary is still relaying");
        holdDuringTheSweep.Should().NotBeNull(
            "nor delete the hold mid-flight: step 1b would then admit a second onboard whose hold this one's own "
            + "step 6 would delete, losing that device's SECRET passcode");
        _apiClient.CompleteCallCount.Should().Be(1);
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull("the primary still settles its own hold");
    }

    [Fact]
    public async Task ResumePendingAsync_FiredInsideTheAbortCloseOut_FindsAnEmptySlot_AndCompletesNothing()
    {
        var handler = CreateHandler();
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-stopped", DeviceOnboardingSessionState.Pending));
        using var stop = new CancellationTokenSource();
        _boundary.CommissionHandler = _ =>
        {
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            return Task.FromResult(Metadata());
        };

        var sweepsInsideTheCloseOut = 0;
        string? holdDuringTheCloseOut = "unset";
        _apiClient.CancelHandler = async (sessionId, cancellationToken) =>
        {
            sweepsInsideTheCloseOut++;
            holdDuringTheCloseOut = await _secureStorage.GetAsync(HoldKey, cancellationToken);
            await handler.ResumePendingAsync(CancellationToken.None);
            return Session(sessionId, DeviceOnboardingSessionState.Cancelled);
        };

        var act = async () => await handler.StartOnboardingAsync(Offer(), stop.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("a user abort propagates, it is not a failure");
        sweepsInsideTheCloseOut.Should().Be(1, "the test is only meaningful if the sweep really did land inside the close-out");
        holdDuringTheCloseOut.Should().BeNull(
            "THE structural fact: an abort can only ever happen before the one place a hold is written, so "
            + "there is nothing in the slot for a sweep to re-POST and nothing for the close-out to delete");
        _apiClient.CompleteCallCount.Should().Be(
            0,
            "the user stopped BEFORE anything was relayed — a sweep inside the close-out must not create the very "
            + "device the stop was meant to prevent");
        _apiClient.CancelledSessionIds.Should().ContainSingle().Which.Should().Be("sess-stopped");
    }

    [Fact]
    public async Task StartOnboardingAsync_AnAbortBeforeTheFabricLine_DeletesNothingFromTheSlot()
    {
        _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-nodelete", DeviceOnboardingSessionState.Pending));
        using var stop = new CancellationTokenSource();
        _boundary.CommissionHandler = _ =>
        {
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            return Task.FromResult(Metadata());
        };

        var act = async () => await CreateHandler().StartOnboardingAsync(Offer(), stop.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _secureStorage.Removes.Should().BeEmpty(
            "a cancellation is NEVER a ground for deleting a hold, and on this path there is provably none "
            + "to delete — so the close-out must not reach for the slot at all");
        _apiClient.CancelledSessionIds.Should().ContainSingle().Which.Should().Be(
            "sess-nodelete", "the SESSION is still closed out: it is still `pending`, which is what cancel accepts");
    }

    [Theory]
    [InlineData(FlushEntry.InWizardRelay)]
    [InlineData(FlushEntry.SweepWithCallerToken)]
    [InlineData(FlushEntry.StartOnboardingInternalFlush)]
    public async Task EveryRelayAndEveryAck_RunsUnderAnUncancellableToken(FlushEntry entry)
    {
        using var caller = new CancellationTokenSource();
        var relayTokens = new List<bool>();
        var ackTokens = new List<bool>();

        _apiClient.CompleteHandler = (_, ct) =>
        {
            relayTokens.Add(ct.CanBeCanceled);

            caller.Cancel();
            return Task.FromResult(Session("sess-scope", DeviceOnboardingSessionState.Succeeded));
        };
        _secureStorage.RemoveHandler = (key, ct) =>
        {
            if (key == HoldKey)
            {
                ackTokens.Add(ct.CanBeCanceled);
            }

            return Task.CompletedTask;
        };

        var handler = CreateHandler();
        switch (entry)
        {
            case FlushEntry.InWizardRelay:
                _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-scope", DeviceOnboardingSessionState.Pending));
                _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
                await handler.StartOnboardingAsync(Offer(), caller.Token);
                break;

            case FlushEntry.SweepWithCallerToken:
                await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-scope", "scope-pass"));
                await handler.ResumePendingAsync(caller.Token);
                break;

            case FlushEntry.StartOnboardingInternalFlush:
                await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-scope", "scope-pass"));
                _apiClient.InitiateHandler = (_, _) => Task.FromResult(Session("sess-new", DeviceOnboardingSessionState.Pending));
                _boundary.CommissionHandler = _ => Task.FromResult(Metadata());
                await handler.StartOnboardingAsync(Offer(), caller.Token);
                break;
        }

        relayTokens.Should().NotBeEmpty("the entry point must actually have relayed, or this asserts nothing");
        relayTokens.Should().NotBeEmpty().And.AllSatisfy(cancellable => cancellable.Should().BeFalse(
            "aborting an in-flight POST /complete strands the row in `commissioning` with no node — the backend "
            + "rethrows the cancellation WITHOUT failing the row — for a device that may already be on the fabric"
            + ". No entry point may hand it a token anyone can fire"));

        ackTokens.Should().NotBeEmpty("the settled relay must actually have acked, or this asserts nothing");
        ackTokens.Should().NotBeEmpty().And.AllSatisfy(cancellable => cancellable.Should().BeFalse(
            "abandoning the ack leaves a hold whose complete has already succeeded: step 1b then refuses every "
            + "future add behind it, and every sweep re-POSTs the SECRET passcode from it"));
    }

    public enum FlushEntry
    {
        InWizardRelay,

        SweepWithCallerToken,

        StartOnboardingInternalFlush,
    }

    [Fact]
    public void The_relay_scope_alphabet_covers_every_seam_member_that_can_reach_a_relay()
    {
        var declared = typeof(IOnboardingHandler)
            .GetMethods()
            .Where(m => typeof(Task).IsAssignableFrom(m.ReturnType) || m.ReturnType.Name.StartsWith("ValueTask", StringComparison.Ordinal))
            .Select(m => m.Name)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        declared.Should().BeEquivalentTo(
            ["StartOnboardingAsync", "ResumePendingAsync"],
            "IOnboardingHandler's operations are the ONLY doors into the relay, and the guarantee quantifies over them. A "
            + "third member — or a rename — means the FlushEntry theory below no longer covers the seam, and a "
            + "relay reachable through a door nobody enumerated is precisely how the caller's token got back into "
            + "one. Found: {0}", string.Join(", ", declared));

        Enum.GetNames<FlushEntry>().Should().BeEquivalentTo(
            ["InWizardRelay", "SweepWithCallerToken", "StartOnboardingInternalFlush"],
            "StartOnboardingAsync is entered twice — once for the hold it writes itself, once for the PREVIOUS "
            + "device's hold it flushes first — and those are different holds under different ownership, "
            + "so they are different cases and neither may be dropped");

        using var real = new CancellationTokenSource();
        real.Token.CanBeCanceled.Should().BeTrue(
            "the assertion in the theory is a real discriminator: CancellationToken.None reports false, a live "
            + "source's token reports true, and it does so WITHOUT the token having to fire first");
        CancellationToken.None.CanBeCanceled.Should().BeFalse();
    }

    [Fact]
    public async Task ResumePendingAsync_CancelledMidRelay_LeavesTheHoldByteIdentical()
    {
        var seeded = HoldJson("sess-mid", "mid-secret", ownerPrincipalId: LivePrincipalId, createdAtUtc: _clock.GetUtcNow());
        await _secureStorage.SetAsync(HoldKey, seeded);

        using var leave = new CancellationTokenSource();
        _apiClient.CompleteHandler = (_, _) =>
        {
            leave.Cancel();
            throw new OperationCanceledException(leave.Token);
        };

        var act = async () => await CreateHandler().ResumePendingAsync(leave.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("a cancellation is not a fault to classify");
        (await _secureStorage.GetAsync(HoldKey)).Should().Be(
            seeded,
            "the hold and the row are left exactly as they were, which is precisely the state the next sweep is "
            + "designed to recover from");
    }

    [Fact]
    public async Task ResumePendingAsync_WithAnAlreadyCancelledToken_TouchesNothing()
    {
        var seeded = HoldJson("sess-pre", "pre-secret", ownerPrincipalId: LivePrincipalId, createdAtUtc: _clock.GetUtcNow());
        await _secureStorage.SetAsync(HoldKey, seeded);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = async () => await CreateHandler().ResumePendingAsync(cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _apiClient.CompleteCallCount.Should().Be(0);
        _secureStorage.Removes.Should().BeEmpty("no cancellation, at any point, may delete the hold");
        (await _secureStorage.GetAsync(HoldKey)).Should().Be(seeded);
    }

    [Fact]
    public async Task ResumePendingAsync_ACancelDuringTheAck_StillCompletesIt()
    {
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-ack", "ack-secret", ownerPrincipalId: LivePrincipalId, createdAtUtc: _clock.GetUtcNow()));

        using var leave = new CancellationTokenSource();
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-ack", DeviceOnboardingSessionState.Succeeded));

        var ackTokenIsCancellable = (bool?)null;
        _secureStorage.RemoveHandler = (key, ct) =>
        {
            if (key == HoldKey)
            {
                ackTokenIsCancellable = ct.CanBeCanceled;
                leave.Cancel();
            }

            return Task.CompletedTask;
        };

        await CreateHandler().ResumePendingAsync(leave.Token);

        ackTokenIsCancellable.Should().BeFalse(
            "the ack belongs to the relay that just settled, not to the screen that started it");
        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull(
            "a SETTLED relay drops its own hold, and a cancellation arriving mid-ack is not a reason to leave "
            + "a completed device's SECRET passcode in the slot wedging step 1b");
    }

    [Fact]
    public async Task ResumePendingAsync_WhenCommissioningCarriesNoNode_KeepsTheHold_AndCountsTheAttempt()
    {
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-nonode", "nonode-secret", ownerPrincipalId: LivePrincipalId, createdAtUtc: _clock.GetUtcNow()));
        _apiClient.CompleteHandler = (_, _) =>
            Task.FromResult(Session("sess-nonode", DeviceOnboardingSessionState.Commissioning, nodeId: null));

        await CreateHandler().ResumePendingAsync();

        var kept = await _secureStorage.GetAsync(HoldKey);
        kept.Should().NotBeNull(
            "this relay did no work at all — the row was already commissioning — so nothing about the hold is settled");
        kept!.Should().Contain("sess-nonode").And.Contain("nonode-secret", "nothing about the held device is lost");
        kept.Should().Contain(
            "\"attempts\":1",
            "…but the attempt is COUNTED, so MaxResumeAttempts and HoldLifetime still bound a live secret");
    }

    [Fact]
    public async Task ResumePendingAsync_WhenCommissioningCarriesANode_DropsTheHold()
    {
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-node", "node-secret", ownerPrincipalId: LivePrincipalId, createdAtUtc: _clock.GetUtcNow()));
        _apiClient.CompleteHandler = (_, _) =>
            Task.FromResult(Session("sess-node", DeviceOnboardingSessionState.Commissioning, nodeId: "matter-node-7"));

        await CreateHandler().ResumePendingAsync();

        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull(
            "NodeId and NodeCommissionedAtUtc are set together by RecordCommissionedNode, so a Commissioning row "
            + "carrying a node is genuinely settled — keeping its hold would refuse every add for the whole "
            + "correlation wait");
    }

    [Fact]
    public async Task StartOnboardingAsync_OverALeftoverHold_RelaysItExactlyOnce()
    {
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-once", "once-pass"));
        _apiClient.CompleteHandler = (_, _) => throw new HttpRequestException("transient network fault");
        _boundary.CommissionHandler = _ => Task.FromResult(Metadata());

        var result = await CreateHandler().StartOnboardingAsync(Offer());

        result.Should().BeNull("step 1b refuses the new onboard while the previous device is unsettled");
        _apiClient.CompleteCallCount.Should().Be(1, "ONE tap, ONE relay of the previous device's hold");
        (await _secureStorage.GetAsync(HoldKey))!.Should().Contain(
            "\"attempts\":1",
            "two relays per tap halve the recovery budget for a SECRET that is only live for 15 minutes");
    }

    [Fact]
    public async Task ResumePendingAsync_WithAnEmptyPermissionSet_StillRelays()
    {
        _session.CurrentUser = TestData.DefaultUser with { Permissions = [] };
        await _secureStorage.SetAsync(HoldKey, LeftoverHoldJson("sess-unknownperm", "unknownperm-pass"));
        _apiClient.CompleteHandler = (_, _) => Task.FromResult(Session("sess-unknownperm", DeviceOnboardingSessionState.Succeeded));

        await CreateHandler().ResumePendingAsync();

        _apiClient.CompleteCallCount.Should().Be(
            1,
            "an empty set is UNKNOWN, not a definitive no. Withholding the relay here forfeits the recovery the "
            + "hold exists for; a POPULATED set lacking devices.onboard is the definitive case, and it is covered by "
            + "ResumePendingAsync_WhenTheSignedInPrincipalMayNotOnboard_NeverTransmitsTheSecret");
    }

    [Fact]
    public async Task ResumePendingAsync_WhenA403ArrivesWithNoLivePrincipal_KeepsTheHoldRatherThanDestroyingIt()
    {
        _session.CurrentUser = null;
        await _secureStorage.SetAsync(
            HoldKey,
            HoldJson("sess-cold403", "cold403-secret", ownerPrincipalId: Guid.NewGuid().ToString(), createdAtUtc: _clock.GetUtcNow()));
        _apiClient.CompleteHandler = (_, _) => throw new ApiException(403, "Forbidden");
        var handler = CreateHandler();

        await handler.ResumePendingAsync();

        var kept = await _secureStorage.GetAsync(HoldKey);
        kept.Should().NotBeNull("we cannot see WHOSE refusal this is, so it is not ours to act on");
        kept!.Should().Contain("\"attempts\":1", "it falls through to the BOUNDED transient arm, which counts it");

        for (var sweep = 0; sweep < 3; sweep++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await handler.ResumePendingAsync();
        }

        (await _secureStorage.GetAsync(HoldKey)).Should().BeNull(
            "MaxResumeAttempts still ends it — 'keep' is never 'keep forever' for a live credential");
    }

    private sealed class RecordingProgress(List<OnboardingHandlerProgress> sink) : IProgress<OnboardingHandlerProgress>
    {
        public void Report(OnboardingHandlerProgress value) => sink.Add(value);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset utcNow = now;

        public override DateTimeOffset GetUtcNow()
        {
            lock (gate)
            {
                return utcNow;
            }
        }

        public void Advance(TimeSpan by)
        {
            lock (gate)
            {
                utcNow += by;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Advance(dueTime);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new ElapsedTimer();
        }

        private sealed class ElapsedTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
