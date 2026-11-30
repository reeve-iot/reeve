using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;

namespace Reeve.Mobile.Tests;

public sealed class OnboardingWireEnumTokenToleranceTests
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    private static readonly Guid InstanceId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static string SessionJsonRaw(string statusToken, string failureKindToken) =>
        $"{{\"sessionId\":\"sess-1\",\"kind\":\"k\",\"pluginInstanceId\":\"{InstanceId}\"," +
        $"\"status\":{statusToken},\"nodeId\":\"node-7\",\"failureKind\":{failureKindToken}," +
        "\"failureReason\":null,\"deviceRef\":\"dev-9\"}";

    private static DeviceOnboardingSessionDto Parse(string statusToken, string failureKindToken)
    {
        var json = SessionJsonRaw(statusToken, failureKindToken);
        var parse = () => JsonSerializer.Deserialize<DeviceOnboardingSessionDto>(json, WebOptions);

        parse.Should().NotThrow(
            "a token this build cannot map is a NORMAL wire value from a server newer than the app; throwing here "
            + "lands in the wizard's catch-all, which reports the server as unreachable and offers a retry that "
            + "re-runs the OS commissioner. Offending body: {0}", json);

        return parse()!;
    }

    public static TheoryData<string, string> UndefinedTokens() => new()
    {
        { "99", "an out-of-range ordinal" },
        { "-1", "a negative ordinal" },
        { "2147483648", "a number too wide for Int32" },
        { "1.5", "a non-integral number" },
        { "null", "an explicitly null discriminator" },
        { "true", "a bool" },
        { "{}", "an empty object" },
        { "{\"kind\":\"Terminal\",\"detail\":{\"code\":7}}", "a scalar discriminator a server grew into an object" },
        { "[]", "an empty array" },
        { "[\"Terminal\",\"Retryable\"]", "a discriminator a server grew into an array" },
    };

    [Theory]
    [MemberData(nameof(UndefinedTokens))]
    public void A_status_token_this_build_cannot_map_reads_back_as_the_Unknown_sentinel(string token, string shape)
    {
        var session = Parse(token, "\"None\"");

        session.Status.Should().Be(
            DeviceOnboardingSessionState.Unknown, "{0} is not a status this build defines, so it is the sentinel", shape);
        session.DeviceRef.Should().Be(
            "dev-9",
            "the members AFTER the discriminator must still parse — that is what proves the converter consumed exactly "
            + "its own value and left the reader on the value's last token");
    }

    [Theory]
    [MemberData(nameof(UndefinedTokens))]
    public void A_failure_kind_token_this_build_cannot_map_reads_back_as_the_Unknown_sentinel(string token, string shape)
    {
        var session = Parse("\"Failed\"", token);

        session.FailureKind.Should().Be(
            DeviceOnboardingFailureReasonKind.Unknown, "{0} is not a failure kind this build defines", shape);
        session.FailureKind.Should().NotBe(
            DeviceOnboardingFailureReasonKind.Retryable,
            "an unreadable classification must never license a re-complete of the session");
        session.Status.Should().Be(
            DeviceOnboardingSessionState.Failed, "the discriminator BEFORE it must be unaffected");
        session.DeviceRef.Should().Be("dev-9", "and the members after it must still parse");
    }

    [Fact]
    public void An_in_range_ordinal_still_resolves_to_the_member_it_names()
    {
        var session = Parse("1", "1");

        session.Status.Should().Be(DeviceOnboardingSessionState.Commissioning, "ordinal 1 is a DEFINED state");
        session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Retryable, "ordinal 1 is a DEFINED kind");

        Parse("0", "0").Status.Should().Be(
            DeviceOnboardingSessionState.Pending, "ordinal 0 is defined too — and it is not the sentinel");
    }

    [Fact]
    public void A_defined_name_still_resolves_to_the_member_it_names()
    {
        var session = Parse("\"Cancelled\"", "\"Terminal\"");

        session.Status.Should().Be(DeviceOnboardingSessionState.Cancelled);
        session.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Terminal);
    }

    [Fact]
    public async Task The_degradation_survives_the_chunked_stream_path_the_client_reads_from()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultBufferSize = 16 };
        var json = SessionJsonRaw("\"Failed\"", "{\"kind\":\"Terminal\",\"detail\":{\"code\":7}}");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var session = await JsonSerializer.DeserializeAsync<DeviceOnboardingSessionDto>(stream, options);

        session!.FailureKind.Should().Be(DeviceOnboardingFailureReasonKind.Unknown);
        session.DeviceRef.Should().Be("dev-9");
    }
}
