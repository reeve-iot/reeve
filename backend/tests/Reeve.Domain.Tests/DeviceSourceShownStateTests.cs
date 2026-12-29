using System.Text.Json;
using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class DeviceSourceShownStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Showing_a_state_replaces_the_values_and_keeps_the_descriptor()
    {
        var source = Source();
        var descriptor = Json("""{"capabilities":[]}""");
        var raw = Json("""{"raw":2}""");
        var typed = Json("""{"typed":2}""");
        source.ShowState(Json("""{"raw":1}"""), Json("""{"typed":1}"""), Now, null, 1);
        source.CurrentState!.UpdateCapabilityDescriptor(descriptor, Now);

        source.ShowState(raw, typed, Now.AddSeconds(1), Now.AddSeconds(2), 7);

        var shown = source.CurrentState!;
        shown.RawPayloadJson.Should().BeSameAs(raw);
        shown.TypedStateJson.Should().BeSameAs(typed);
        shown.CapturedAtUtc.Should().Be(Now.AddSeconds(1));
        shown.SourceObservedAtUtc.Should().Be(Now.AddSeconds(2));
        shown.StateVersion.Should().Be(7);
        shown.CapabilityDescriptorJson.Should().BeSameAs(descriptor);
    }

    [Theory]
    [InlineData(-60, 0)]
    [InlineData(60, 60)]
    public void Showing_a_state_never_moves_last_seen_back(int capturedOffsetSeconds, int expectedOffsetSeconds)
    {
        var source = Source();
        source.ShowState(null, null, Now, null, 1);

        source.ShowState(null, null, Now.AddSeconds(capturedOffsetSeconds), null, 2);

        source.CurrentState!.LastSeenAtUtc.Should().Be(Now.AddSeconds(expectedOffsetSeconds));
    }

    private static DeviceSource Source() => new(Guid.NewGuid(), "ext-1", "Light", null, Now);

    private static JsonDocument Json(string text) => JsonDocument.Parse(text);
}
