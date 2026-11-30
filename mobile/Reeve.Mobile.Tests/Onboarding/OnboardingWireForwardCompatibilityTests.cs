using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services.Onboarding;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

public sealed class OnboardingWireForwardCompatibilityTests
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    private static readonly Guid InstanceId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private const string FutureStatusName = "AwaitingCloudHandoff";

    private const string FutureFailureKindName = "SoftTimeout";

    private static string SessionJson(string status, string failureKind = "None") =>
        $"{{\"sessionId\":\"sess-1\",\"kind\":\"k\",\"pluginInstanceId\":\"{InstanceId}\"," +
        $"\"status\":\"{status}\",\"nodeId\":null,\"failureKind\":\"{failureKind}\"," +
        "\"failureReason\":null,\"deviceRef\":null}";

    private static string OffersJson() =>
        $"[{{\"kind\":\"k\",\"pluginInstanceId\":\"{InstanceId}\",\"displayName\":\"Hub\",\"context\":{{\"thread\":null}}}}]";

    [Fact]
    public void An_unrecognised_status_or_failure_kind_name_reads_back_as_the_Unknown_sentinel()
    {
        var json = SessionJson(FutureStatusName, FutureFailureKindName);

        var parse = () => JsonSerializer.Deserialize<DeviceOnboardingSessionDto>(json, WebOptions);

        parse.Should().NotThrow(
            "a home server on :latest is routinely newer than the installed app, so a status name this build does not "
            + "define is a NORMAL wire value. A JsonException here lands in the view-model's catch-all, which reports "
            + "the server as unreachable and offers a retry that re-runs the OS commissioner");

        var session = parse()!;
        session.Status.Should().Be(
            DeviceOnboardingSessionState.Unknown, "an unreadable status is the sentinel, not a guess");
        session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Unknown);
        session.FailureKind.Should().NotBe(
            DeviceOnboardingFailureReasonKind.Retryable,
            "an unreadable classification must never license a re-complete of the session");
        session.SessionId.Should().Be("sess-1", "the rest of the DTO must still parse — this is degradation, not a drop");
    }

    [Fact]
    public void Every_wire_name_this_build_defines_still_reads_back_exactly()
    {
        foreach (var state in Enum.GetValues<DeviceOnboardingSessionState>())
        {
            JsonSerializer.Deserialize<DeviceOnboardingSessionDto>(SessionJson(state.ToString()), WebOptions)!
                .Status.Should().Be(state, "the defined state {0} must survive the wire unchanged", state);
        }

        foreach (var kind in Enum.GetValues<DeviceOnboardingFailureReasonKind>())
        {
            JsonSerializer.Deserialize<DeviceOnboardingSessionDto>(SessionJson("Failed", kind.ToString()), WebOptions)!
                .FailureKind.Should().Be(kind, "the defined failure kind {0} must survive the wire unchanged", kind);
        }

        JsonSerializer.Deserialize<DeviceOnboardingSessionDto>(SessionJson("Cancelled"), WebOptions)!
            .Status.Should().Be(DeviceOnboardingSessionState.Cancelled);
    }

    [Fact]
    public void The_sentinel_itself_travels_as_a_NAME_never_an_ordinal()
    {
        var session = new DeviceOnboardingSessionDto(
            "sess-1", "k", InstanceId, DeviceOnboardingSessionState.Unknown,
            null, DeviceOnboardingFailureReasonKind.Unknown, null, null);

        var json = JsonSerializer.Serialize(session, WebOptions);

        json.Should().Contain("\"status\":\"Unknown\"").And.Contain("\"failureKind\":\"Unknown\"");
        json.Should().NotContain("\"status\":5", "the wire form is the member NAME, never the ordinal");
        JsonSerializer.Deserialize<DeviceOnboardingSessionDto>(json, WebOptions).Should().Be(session);
    }

    [Fact]
    public async Task A_status_this_build_cannot_read_settles_the_wizard_and_never_re_runs_the_commissioner()
    {
        var stub = new StubOnboardingServer(SessionJson(FutureStatusName));
        var dialogs = new FakeDialogService();
        var navigator = new FakeNavigator();
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var vm = CreateViewModel(stub, handler, dialogs, navigator);

        await vm.LoadOffersAsync();
        await vm.StartAsync(vm.Offers.Single());

        vm.Outcome.Should().NotBeNull("an unreadable status is a TERMINAL outcome, not a silent stall");
        vm.Outcome!.Kind.Should().Be(OnboardingOutcomeKind.StatusNotUnderstood);
        vm.Outcome.Kind.Should().NotBe(
            OnboardingOutcomeKind.CouldNotStart,
            "the server answered — reporting it as unreachable names the wrong cause AND offers a retry that "
            + "re-commissions a device that may already have joined the fabric");
        vm.Outcome.CanRetry.Should().BeFalse("the one action here can only be to close");
        vm.Outcome.Cause.Should().Contain(
            "Update the app", "the disposition for an unknown KIND, applied to an unknown STATUS");
        vm.Outcome.Cause.Should().NotContain(
            "couldn't reach your home server", "that is the CouldNotStart body and it would be a lie here");
        vm.Outcome.Cause.Should().NotContain(FutureStatusName, "no raw wire token reaches the user");
        dialogs.Alerts.Should().BeEmpty("a terminal state is a step-shaped body, never a modal");

        stub.SessionReads.Should().Be(
            1,
            "a state the app cannot classify is NOT evidence that the flow is still running, so it must not fall into "
            + "the keep-waiting arm and poll out the whole bound before announcing setup was still in progress");
        vm.DisclosureDetail.Should().NotBe(
            "Getting ready.", "the disclosure row is sourced from real state; it must not narrate a status it cannot read");

        await vm.OutcomeActionAsync();

        handler.StartedOffers.Should().HaveCount(1, "the wizard must not re-commission on a status it cannot read");
        navigator.LastRoute.Should().Be("back");
        vm.HasOutcome.Should().BeFalse();
        vm.Step.Should().Be(OnboardingWizardStep.Choosing);
    }

    [Fact]
    public async Task The_one_read_assertion_is_measured_against_a_harness_that_can_poll_repeatedly()
    {
        var stub = new StubOnboardingServer(SessionJson("Commissioning"));
        var handler = new FakeOnboardingHandler("k") { ReturnedSessionId = "sess-1" };
        var vm = CreateViewModel(stub, handler, new FakeDialogService(), new FakeNavigator());

        await vm.LoadOffersAsync();
        await vm.StartAsync(vm.Offers.Single());

        stub.SessionReads.Should().BeGreaterThan(
            1, "a genuinely non-terminal status keeps waiting — that arm is reachable and still works");
        vm.Outcome!.Kind.Should().Be(
            OnboardingOutcomeKind.StillFinishing, "the bounded-wait body is stable");
    }

    private static OnboardingViewModel CreateViewModel(
        StubOnboardingServer stub,
        FakeOnboardingHandler handler,
        FakeDialogService dialogs,
        FakeNavigator navigator)
    {
        var httpClient = new HttpClient(stub);
        var apiClient = new OnboardingApiClient(httpClient, new FakeSessionManager { BaseUrl = "https://home.example/" });

        return new OnboardingViewModel(
            apiClient,
            new OnboardingHandlerRegistry([handler]),
            dialogs,
            navigator,
            new FakeSettingsService(),
            (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });
    }

    private sealed class StubOnboardingServer(string sessionJson) : HttpMessageHandler
    {
        public int SessionReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            string body;
            if (path.EndsWith("/offers", StringComparison.Ordinal))
            {
                body = OffersJson();
            }
            else
            {
                SessionReads++;
                body = sessionJson;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
