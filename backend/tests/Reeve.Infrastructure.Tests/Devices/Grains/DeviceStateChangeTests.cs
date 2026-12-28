using AwesomeAssertions;
using Reeve.Infrastructure.Devices.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.Grains;

public sealed class DeviceStateChangeTests
{
    [Theory]
    [InlineData("""{"on":true,"level":1,"lastUpdateUtc":"2026-05-04T10:00:00Z"}""", """{"level": 1.0, "on": true, "lastUpdateUtc": "2026-05-04T10:00:09Z"}""", true)]
    [InlineData("""{"on":true}""", """{"on":true,"lastUpdateUtc":"2026-05-04T10:00:09Z"}""", true)]
    [InlineData("""{"on":true}""", """{"on":false}""", false)]
    [InlineData("""{"on":true}""", """{"on":true,"level":1}""", false)]
    [InlineData("""{"on":true,"level":1}""", """{"on":true}""", false)]
    [InlineData("""{"a":{"lastUpdateUtc":1}}""", """{"a":{"lastUpdateUtc":2}}""", false)]
    [InlineData(null, """{"on":true}""", false)]
    [InlineData("""{"on":true}""", null, false)]
    [InlineData(null, null, true)]
    public void Typed_states_are_the_same_when_only_their_layout_and_update_time_differ(string? held, string? reported, bool same) =>
        DeviceStateChange.SameTypedState(held, reported).Should().Be(same);

    [Theory]
    [InlineData("""{"a":1,"b":[1,2]}""", """{"b": [1, 2], "a": 1}""", true)]
    [InlineData("""{"lastUpdateUtc":1}""", """{"lastUpdateUtc":2}""", false)]
    [InlineData("""[1,2]""", """[2,1]""", false)]
    [InlineData(null, "{}", false)]
    public void Raw_payloads_are_the_same_when_only_their_layout_differs(string? held, string? reported, bool same) =>
        DeviceStateChange.SameRawPayload(held, reported).Should().Be(same);
}
