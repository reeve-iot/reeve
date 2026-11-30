using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services.Onboarding;

namespace Reeve.Mobile.Tests;

public sealed class IosServerContractUnchangedTests
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    private static readonly Guid SampleInstanceId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private const string SecretPasscode = "20202021";
    private const string SecretDatasetTlv = "0e080000000000010000000300001235060004001fffe0";

    private static readonly DeviceOnboardingNetworkLocationDto SampleNetworkLocation = new("192.168.1.50", 5540);

    private static readonly DeviceOnboardingDeviceDescriptorDto SampleDescriptor = new(4660, 22136, 265);

    private static readonly DeviceOnboardingThreadDatasetDto SampleThreadDataset =
        new(SecretDatasetTlv, "ae1b2c3d4e5f6071");

    private static readonly DeviceOnboardingContextDto SampleContext = new(SampleThreadDataset);

    private static readonly DeviceOnboardingOfferDto SampleOffer =
        new("matter", SampleInstanceId, "Matter over Thread", SampleContext);

    private static readonly InitiateDeviceOnboardingRequest SampleInitiate =
        new("matter", SampleInstanceId);

    private static readonly CompleteDeviceOnboardingRequest SampleComplete =
        new("session-abc-123", SampleNetworkLocation, SecretPasscode, SampleDescriptor);

    private static readonly DeviceOnboardingSessionDto SampleSucceededSession =
        new("session-abc-123", "matter", SampleInstanceId, DeviceOnboardingSessionState.Succeeded,
            "0x000000000001B669", DeviceOnboardingFailureReasonKind.None, null, "device-7f3a");

    private static readonly DeviceOnboardingSessionDto SampleFailedSession =
        new("session-def-456", "matter", SampleInstanceId, DeviceOnboardingSessionState.Failed,
            null, DeviceOnboardingFailureReasonKind.Retryable, "adapter timed out", null);

    [Fact]
    public void InitiateRequest_serializes_to_frozen_wire_json()
    {
        JsonSerializer.Serialize(SampleInitiate, WebOptions)
            .Should().Be("{\"kind\":\"matter\",\"pluginInstanceId\":\"11111111-1111-1111-1111-111111111111\"}");
    }

    [Fact]
    public void NetworkLocation_serializes_to_frozen_wire_json()
    {
        JsonSerializer.Serialize(SampleNetworkLocation, WebOptions)
            .Should().Be("{\"ipAddress\":\"192.168.1.50\",\"port\":5540}");
    }

    [Fact]
    public void DeviceDescriptor_serializes_to_frozen_wire_json()
    {
        JsonSerializer.Serialize(SampleDescriptor, WebOptions)
            .Should().Be("{\"vendorId\":4660,\"productId\":22136,\"deviceType\":265}");
    }

    [Fact]
    public void ThreadDataset_serializes_to_frozen_wire_json()
    {
        JsonSerializer.Serialize(SampleThreadDataset, WebOptions)
            .Should().Be(
                "{\"operationalDatasetTlv\":\"0e080000000000010000000300001235060004001fffe0\"," +
                "\"borderAgentId\":\"ae1b2c3d4e5f6071\"}");
    }

    [Fact]
    public void Context_serializes_to_frozen_wire_json()
    {
        JsonSerializer.Serialize(SampleContext, WebOptions)
            .Should().Be(
                "{\"thread\":{\"operationalDatasetTlv\":\"0e080000000000010000000300001235060004001fffe0\"," +
                "\"borderAgentId\":\"ae1b2c3d4e5f6071\"}}");
    }

    [Fact]
    public void Offer_serializes_to_frozen_wire_json()
    {
        JsonSerializer.Serialize(SampleOffer, WebOptions)
            .Should().Be(
                "{\"kind\":\"matter\",\"pluginInstanceId\":\"11111111-1111-1111-1111-111111111111\"," +
                "\"displayName\":\"Matter over Thread\"," +
                "\"context\":{\"thread\":{\"operationalDatasetTlv\":\"0e080000000000010000000300001235060004001fffe0\"," +
                "\"borderAgentId\":\"ae1b2c3d4e5f6071\"}}," +
                "\"isAvailable\":true,\"unavailableReason\":null}");
    }

    [Fact]
    public void An_unavailable_offer_serializes_to_frozen_wire_json()
    {
        var unavailable = SampleOffer with { };
        unavailable = new DeviceOnboardingOfferDto(
            unavailable.Kind, unavailable.PluginInstanceId, unavailable.DisplayName, new DeviceOnboardingContextDto())
        {
            IsAvailable = false,
            UnavailableReason = "This integration did not respond in time. It may be busy or offline.",
        };

        JsonSerializer.Serialize(unavailable, WebOptions)
            .Should().Be(
                "{\"kind\":\"matter\",\"pluginInstanceId\":\"11111111-1111-1111-1111-111111111111\"," +
                "\"displayName\":\"Matter over Thread\",\"context\":{\"thread\":null}," +
                "\"isAvailable\":false," +
                "\"unavailableReason\":\"This integration did not respond in time. It may be busy or offline.\"}");
    }

    [Fact]
    public void CompleteRequest_serializes_to_frozen_wire_json()
    {
        JsonSerializer.Serialize(SampleComplete, WebOptions)
            .Should().Be(
                "{\"sessionId\":\"session-abc-123\"," +
                "\"networkLocation\":{\"ipAddress\":\"192.168.1.50\",\"port\":5540}," +
                "\"passcode\":\"20202021\"," +
                "\"deviceDescriptor\":{\"vendorId\":4660,\"productId\":22136,\"deviceType\":265}}");
    }

    [Fact]
    public void SucceededSession_serializes_to_frozen_wire_json()
    {
        JsonSerializer.Serialize(SampleSucceededSession, WebOptions)
            .Should().Be(
                "{\"sessionId\":\"session-abc-123\",\"kind\":\"matter\"," +
                "\"pluginInstanceId\":\"11111111-1111-1111-1111-111111111111\"," +
                "\"status\":\"Succeeded\",\"nodeId\":\"0x000000000001B669\"," +
                "\"failureKind\":\"None\",\"failureReason\":null,\"deviceRef\":\"device-7f3a\"}");
    }

    [Fact]
    public void FailedSession_serializes_to_frozen_wire_json()
    {
        JsonSerializer.Serialize(SampleFailedSession, WebOptions)
            .Should().Be(
                "{\"sessionId\":\"session-def-456\",\"kind\":\"matter\"," +
                "\"pluginInstanceId\":\"11111111-1111-1111-1111-111111111111\"," +
                "\"status\":\"Failed\",\"nodeId\":null," +
                "\"failureKind\":\"Retryable\",\"failureReason\":\"adapter timed out\",\"deviceRef\":null}");
    }

    [Fact]
    public void Session_state_and_failure_enums_serialize_as_pascalcase_strings_not_ordinals()
    {
        var succeeded = JsonSerializer.Serialize(SampleSucceededSession, WebOptions);
        var failed = JsonSerializer.Serialize(SampleFailedSession, WebOptions);

        succeeded.Should().Contain("\"status\":\"Succeeded\"");
        succeeded.Should().Contain("\"failureKind\":\"None\"");
        failed.Should().Contain("\"status\":\"Failed\"");
        failed.Should().Contain("\"failureKind\":\"Retryable\"");

        succeeded.Should().NotContain("\"status\":2", "the session state must be a wire STRING, not an ordinal");
        succeeded.Should().NotContain("\"failureKind\":0", "the failure kind must be a wire STRING, not an ordinal");
        failed.Should().NotContain("\"status\":3", "the session state must be a wire STRING, not an ordinal");
        failed.Should().NotContain("\"failureKind\":1", "the failure kind must be a wire STRING, not an ordinal");
    }

    [Fact]
    public void All_wire_dtos_roundtrip_by_value()
    {
        RoundTrips(SampleInitiate);
        RoundTrips(SampleNetworkLocation);
        RoundTrips(SampleDescriptor);
        RoundTrips(SampleThreadDataset);
        RoundTrips(SampleContext);
        RoundTrips(SampleOffer);
        RoundTrips(SampleComplete);
        RoundTrips(SampleSucceededSession);
        RoundTrips(SampleFailedSession);
    }

    private static void RoundTrips<T>(T original)
    {
        var json = JsonSerializer.Serialize(original, WebOptions);
        var back = JsonSerializer.Deserialize<T>(json, WebOptions);
        back.Should().Be(original, "the wire DTO {0} must survive a JSON round-trip unchanged", typeof(T).Name);
    }

    [Fact]
    public void CompleteRequest_ToString_redacts_the_secret_passcode()
    {
        var text = SampleComplete.ToString();

        text.Should().NotContain(SecretPasscode,
            "the commissioning passcode is SECRET and must never leak through record printing / logging");
        text.Should().Contain("***REDACTED***", "the passcode field must be replaced by a redaction marker");
        text.Should().Contain("session-abc-123");
    }

    [Fact]
    public void ThreadDataset_ToString_redacts_the_operational_dataset_tlv()
    {
        var text = SampleThreadDataset.ToString();

        text.Should().NotContain(SecretDatasetTlv,
            "the Thread operational dataset TLV embeds the network key → SECRET; it must never leak via ToString");
        text.Should().Contain("***REDACTED***", "the operationalDatasetTlv field must be replaced by a redaction marker");
        text.Should().Contain("ae1b2c3d4e5f6071");
    }

    [Fact]
    public async Task Client_drives_exactly_the_known_onboarding_endpoints()
    {
        var handler = new CapturingHandler();
        using var httpClient = new HttpClient(handler);
        var client = new OnboardingApiClient(httpClient, new FakeSessionManager { BaseUrl = "https://home.example/" });

        const string sessionId = "abc-123";
        await client.GetOffersAsync();
        await client.InitiateAsync(SampleInitiate);
        await client.CompleteAsync(SampleComplete);
        await client.GetSessionAsync(sessionId);
        await client.CancelAsync(sessionId);

        handler.Calls.Should().BeEquivalentTo(
            new[]
            {
                "GET /api/onboarding/offers",
                "POST /api/onboarding/initiate",
                "POST /api/onboarding/complete",
                $"GET /api/onboarding/session/{sessionId}",
                $"POST /api/onboarding/session/{sessionId}/cancel",
            },
            "iOS reuses the SAME five server endpoints; adding a sixth (or renaming/re-verbing one) would breach the " +
            "ZERO-new-endpoint guarantee");
    }

    [Fact]
    public void IOnboardingApiClient_exposes_exactly_the_known_onboarding_members()
    {
        var methodNames = typeof(IOnboardingApiClient).GetMethods().Select(m => m.Name).ToList();

        methodNames.Should().BeEquivalentTo(
            new[]
            {
                nameof(IOnboardingApiClient.GetOffersAsync),
                nameof(IOnboardingApiClient.InitiateAsync),
                nameof(IOnboardingApiClient.CompleteAsync),
                nameof(IOnboardingApiClient.GetSessionAsync),
                nameof(IOnboardingApiClient.CancelAsync),
            },
            "a new iOS-specific server call would show up as a 6th interface member and breach the ZERO-new-endpoint " +
            "guarantee");
        methodNames.Should().HaveCount(5, "the onboarding client surface is exactly the five shared endpoints");
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add($"{request.Method.Method} {path}");

            var body = path.EndsWith("/offers", StringComparison.Ordinal)
                ? "[]"
                : JsonSerializer.Serialize(SampleSucceededSession, WebOptions);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
