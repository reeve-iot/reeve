using AwesomeAssertions;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceCapabilityResolutionTests
{
    private static readonly Guid Low = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid High = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private static SourceCapabilities Source(Guid id, int priority, params DeviceCapabilityDefinition[] capabilities) =>
        new(id, priority, capabilities);

    private static DeviceCapabilityDefinition Cap(string key, string name, bool controllable, string? unit, params string[] allowed) =>
        new(key, name, controllable, unit, allowed.Length == 0 ? null : allowed);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_key_two_sources_declare_is_controllable_when_any_controls_it_and_takes_the_other_attributes_from_the_higher_priority_source(bool reverseInput)
    {
        var preferred = Source(High, 0, Cap("mode", "Mode (read-only)", false, "C", "auto"));
        var fallback = Source(Low, 1, Cap("mode", "Mode", true, "F", "auto", "manual"));
        IEnumerable<SourceCapabilities> input = reverseInput ? [fallback, preferred] : [preferred, fallback];

        var resolved = DeviceCapabilityRows.Resolve(input).Should().ContainSingle().Subject;

        resolved.IsControllable.Should().BeTrue();
        resolved.DisplayName.Should().Be("Mode (read-only)");
        resolved.Unit.Should().Be("C");
        resolved.AllowedValues.Should().BeEquivalentTo("auto");
    }

    [Fact]
    public void A_key_only_the_lower_priority_source_declares_keeps_that_source_s_attributes()
    {
        var resolved = DeviceCapabilityRows.Resolve([
            Source(High, 0, Cap("temperature", "Temperature", false, "C")),
            Source(Low, 1, Cap("battery", "Battery", true, "%")),
        ]);

        resolved.Should().HaveCount(2);
        resolved.Single(c => c.Key == "battery").Should().BeEquivalentTo(Cap("battery", "Battery", true, "%"));
    }

    [Fact]
    public void Equal_priorities_resolve_to_the_same_attributes_whatever_the_input_order()
    {
        var a = Source(Low, 0, Cap("level", "A", false, "x"));
        var b = Source(High, 0, Cap("level", "B", false, "y"));

        var forward = DeviceCapabilityRows.Resolve([a, b]).Single();
        var backward = DeviceCapabilityRows.Resolve([b, a]).Single();

        backward.Should().BeEquivalentTo(forward);
        forward.DisplayName.Should().Be("A");
    }
}
