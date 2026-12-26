using System.Net;
using System.Text;
using AwesomeAssertions;
using Reeve.Mobile.Core.Services.Ecosystems;

namespace Reeve.Mobile.Tests;

public sealed class EcosystemsApiClientTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            return Task.FromResult(responder(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static (EcosystemsApiClient Client, StubHttpMessageHandler Handler, FakeSessionManager Session) Sut(
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHttpMessageHandler(responder);
        var session = new FakeSessionManager();
        return (new EcosystemsApiClient(new HttpClient(handler), session), handler, session);
    }

    private const string OpenWindowBody = """
        {
          "commissioned": false,
          "windowOpen": true,
          "vendorId": 65521,
          "productId": 32769,
          "windowKind": "enhanced",
          "qrCodePayload": "MT:Y.K9042C00KA0648G00",
          "manualPairingCode": "34970112332",
          "windowExpiresAtUtc": "2026-07-25T10:15:00Z"
        }
        """;

    private const string ClosedWindowBody = """
        {
          "commissioned": true,
          "windowOpen": false,
          "vendorId": 65521,
          "productId": 32769,
          "windowKind": null,
          "qrCodePayload": null,
          "manualPairingCode": null,
          "windowExpiresAtUtc": null
        }
        """;

    [Fact]
    public async Task The_entry_read_targets_the_UNVERSIONED_integrations_route()
    {
        var (client, handler, _) = Sut(_ => Json(HttpStatusCode.OK, $$"""{ "commissioning": {{OpenWindowBody}} }"""));

        await client.GetCommissioningStateAsync();

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Path.Should().Be("/api/integrations/matter-bridge");
    }

    [Fact]
    public async Task Entry_is_a_READ_and_never_posts_to_the_open_route()
    {
        var (client, handler, _) = Sut(_ => Json(HttpStatusCode.OK, $$"""{ "commissioning": {{OpenWindowBody}} }"""));

        await client.GetCommissioningStateAsync();

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Get);
        handler.Requests.Should().NotContain(r => r.Path.EndsWith("/commissioning/open", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_explicit_open_posts_to_the_commissioning_open_route()
    {
        var (client, handler, _) = Sut(_ => Json(HttpStatusCode.OK, OpenWindowBody));

        var result = await client.OpenCommissioningWindowAsync();

        handler.Requests.Should().ContainSingle();
        handler.Requests[0].Method.Should().Be(HttpMethod.Post);
        handler.Requests[0].Path.Should().Be("/api/integrations/matter-bridge/commissioning/open");
        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.WindowOpen);
    }

    [Fact]
    public async Task A_200_OK_with_a_NULL_body_is_a_first_class_NoSnapshot_outcome_and_never_throws()
    {
        var (client, _, _) = Sut(_ => Json(HttpStatusCode.OK, "null"));

        var result = await client.OpenCommissioningWindowAsync();

        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.NoSnapshot);
        result.State.Should().BeNull();
        result.Reason.Should().BeNull("a missing snapshot is not a failure");
    }

    [Fact]
    public async Task A_200_OK_whose_nested_commissioning_snapshot_is_null_is_also_NoSnapshot()
    {
        var (client, _, _) = Sut(_ => Json(HttpStatusCode.OK, """{ "healthStatus": "unknown", "commissioning": null }"""));

        var result = await client.GetCommissioningStateAsync();

        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.NoSnapshot);
        result.State.Should().BeNull();
    }

    [Fact]
    public async Task A_body_with_WindowOpen_false_is_a_first_class_WindowClosed_outcome_and_never_throws()
    {
        var (client, _, _) = Sut(_ => Json(HttpStatusCode.OK, $$"""{ "commissioning": {{ClosedWindowBody}} }"""));

        var result = await client.GetCommissioningStateAsync();

        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.WindowClosed);
        result.Reason.Should().BeNull("a closed window is the ordinary state, not an error");
        result.State.Should().NotBeNull();
        result.State!.WindowOpen.Should().BeFalse();
        result.State.Commissioned.Should().BeTrue();
    }

    [Fact]
    public async Task An_open_window_projects_the_nested_snapshot_verbatim()
    {
        var (client, _, _) = Sut(_ => Json(HttpStatusCode.OK, $$"""{ "commissioning": {{OpenWindowBody}} }"""));

        var result = await client.GetCommissioningStateAsync();

        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.WindowOpen);
        result.State.Should().NotBeNull();
        result.State!.QrCodePayload.Should().Be("MT:Y.K9042C00KA0648G00");
        result.State.ManualPairingCode.Should().Be("34970112332");
        result.State.WindowKind.Should().Be("enhanced");
        result.State.VendorId.Should().Be(65521);
        result.State.ProductId.Should().Be(32769);
    }

    [Fact]
    public async Task A_400_maps_to_the_typed_BridgeNotConnected_reason_and_not_to_the_server_sentence()
    {
        const string serverProblem = """
            { "title": "Bad Request", "detail": "The Matter bridge is not connected. Enable it and ensure the sidecar is running, then retry.", "status": 400 }
            """;
        var (client, _, _) = Sut(_ => Json(HttpStatusCode.BadRequest, serverProblem));

        var result = await client.OpenCommissioningWindowAsync();

        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.Failed);
        result.Reason.Should().Be(EcosystemsFailureReason.BridgeNotConnected);
        result.State.Should().BeNull();
    }

    [Fact]
    public async Task A_403_maps_to_the_typed_NotPermitted_reason()
    {
        var (client, _, session) = Sut(_ => Json(HttpStatusCode.Forbidden, """{ "title": "Forbidden", "status": 403 }"""));

        var result = await client.GetCommissioningStateAsync();

        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.Failed);
        result.Reason.Should().Be(EcosystemsFailureReason.NotPermitted);
        session.UnauthorizedNotifications.Should().Be(0, "a 403 is a refusal, not a dead session");
    }

    [Fact]
    public async Task A_401_tears_the_session_down_and_maps_to_SessionExpired()
    {
        var (client, _, session) = Sut(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var result = await client.GetCommissioningStateAsync();

        result.Reason.Should().Be(EcosystemsFailureReason.SessionExpired);
        session.UnauthorizedNotifications.Should().Be(1);
    }

    [Fact]
    public async Task A_500_maps_to_Unreachable_rather_than_throwing()
    {
        var (client, _, _) = Sut(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var result = await client.GetCommissioningStateAsync();

        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.Failed);
        result.Reason.Should().Be(EcosystemsFailureReason.Unreachable);
    }

    [Fact]
    public async Task A_transport_failure_maps_to_Unreachable_rather_than_throwing()
    {
        var (client, _, _) = Sut(_ => throw new HttpRequestException("no route to host"));

        var result = await client.GetCommissioningStateAsync();

        result.Reason.Should().Be(EcosystemsFailureReason.Unreachable);
    }

    [Fact]
    public async Task An_unreadable_200_body_maps_to_Unreachable_rather_than_throwing()
    {
        var (client, _, _) = Sut(_ => Json(HttpStatusCode.OK, "<html>proxy interstitial</html>"));

        var result = await client.GetCommissioningStateAsync();

        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.Failed);
        result.Reason.Should().Be(EcosystemsFailureReason.Unreachable);
    }

    [Fact]
    public async Task A_500_on_the_OPEN_maps_to_OutcomeUnknown_because_the_window_may_have_opened_anyway()
    {
        var (client, _, _) = Sut(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var result = await client.OpenCommissioningWindowAsync();

        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.Failed);
        result.Reason.Should().Be(EcosystemsFailureReason.OutcomeUnknown);
        result.Reason.Should().NotBe(
            EcosystemsFailureReason.Unreachable,
            "Unreachable's copy claims nothing has been changed, which the open cannot know");
    }

    [Fact]
    public async Task An_unreadable_200_on_the_OPEN_maps_to_OutcomeUnknown_because_a_window_almost_certainly_DID_open()
    {
        var (client, _, _) = Sut(_ => Json(HttpStatusCode.OK, "<html>proxy interstitial</html>"));

        var result = await client.OpenCommissioningWindowAsync();

        result.Reason.Should().Be(EcosystemsFailureReason.OutcomeUnknown);
    }

    [Fact]
    public async Task A_transport_failure_on_the_OPEN_maps_to_OutcomeUnknown_because_the_answer_may_be_what_was_lost()
    {
        var (client, _, _) = Sut(_ => throw new HttpRequestException("connection reset"));

        var result = await client.OpenCommissioningWindowAsync();

        result.Reason.Should().Be(EcosystemsFailureReason.OutcomeUnknown);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, EcosystemsFailureReason.BridgeNotConnected)]
    [InlineData(HttpStatusCode.Forbidden, EcosystemsFailureReason.NotPermitted)]
    [InlineData(HttpStatusCode.Unauthorized, EcosystemsFailureReason.SessionExpired)]
    public async Task A_DEFINITIVE_refusal_keeps_its_own_reason_on_the_open_too(
        HttpStatusCode status,
        EcosystemsFailureReason expected)
    {
        var (client, _, _) = Sut(_ => new HttpResponseMessage(status));

        var result = await client.OpenCommissioningWindowAsync();

        result.Reason.Should().Be(expected);
    }

    [Theory]
    [InlineData("capability_switched_off", EcosystemsFailureReason.SwitchedOff)]
    [InlineData("something_else", EcosystemsFailureReason.OutcomeUnknown)]
    public async Task A_409_on_the_OPEN_is_SwitchedOff_only_when_the_server_names_the_switch(
        string errorCode,
        EcosystemsFailureReason expected)
    {
        var (client, _, _) = Sut(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent($$"""{"errorCode":"{{errorCode}}"}""", Encoding.UTF8, "application/problem+json"),
        });

        var result = await client.OpenCommissioningWindowAsync();

        result.Reason.Should().Be(expected);
    }

    [Fact]
    public async Task A_200_with_an_EMPTY_body_is_NoSnapshot()
    {
        var (client, _, _) = Sut(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Empty) });

        var result = await client.OpenCommissioningWindowAsync();

        result.Outcome.Should().Be(EcosystemsCommissioningOutcome.NoSnapshot);
    }

    [Fact]
    public async Task A_caller_cancellation_still_surfaces_as_a_cancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var (client, _, _) = Sut(_ => Json(HttpStatusCode.OK, "null"));

        var act = () => client.GetCommissioningStateAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
