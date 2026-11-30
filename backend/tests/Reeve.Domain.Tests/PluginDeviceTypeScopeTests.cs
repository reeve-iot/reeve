using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;

namespace Reeve.Domain.Tests;

public sealed class PluginDeviceTypeScopeTests
{
    [Theory]
    [MemberData(nameof(AllCanonicalNames))]
    public void TryParseName_parses_every_canonical_member_by_name(string name)
    {
        PluginDeviceTypeScope.TryParseName(name, out var dt).Should().BeTrue();
        dt.ToString().Should().Be(name);
    }

    public static IEnumerable<object[]> AllCanonicalNames() =>
        Enum.GetNames<DeviceType>().Select(n => new object[] { n });

    [Theory]
    [InlineData("lock", DeviceType.Lock)]
    [InlineData("LOCK", DeviceType.Lock)]
    [InlineData("Lock", DeviceType.Lock)]
    [InlineData("climate", DeviceType.Climate)]
    [InlineData("mediaPlayer", DeviceType.MediaPlayer)]
    public void TryParseName_is_case_insensitive(string token, DeviceType expected)
    {
        PluginDeviceTypeScope.TryParseName(token, out var dt).Should().BeTrue();
        dt.Should().Be(expected);
    }

    [Theory]
    [InlineData("Thermostat")]
    [InlineData("Doorbell")]
    [InlineData("")]
    [InlineData("   ")]
    public void TryParseName_rejects_unknown_or_blank(string token) =>
        PluginDeviceTypeScope.TryParseName(token, out _).Should().BeFalse();

    [Fact]
    public void Camera_is_a_scopable_canonical_type()
    {
        PluginDeviceTypeScope.TryParseName("Camera", out var parsed).Should().BeTrue();
        parsed.Should().Be(DeviceType.Camera);
    }

    [Theory]
    [InlineData("6")]
    [InlineData("06")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+4")]
    public void TryParseName_rejects_ordinal_strings(string token)
    {
        PluginDeviceTypeScope.TryParseName(token, out var dt).Should().BeFalse();
        dt.Should().NotBe(DeviceType.Lock);
    }

    [Fact]
    public void From_and_FromNames_treat_empty_as_AllTypes()
    {
        PluginDeviceTypeScope.From(Array.Empty<DeviceType>()).IsAllTypes.Should().BeTrue();
        PluginDeviceTypeScope.FromNames(Array.Empty<string>()).IsAllTypes.Should().BeTrue();
        PluginDeviceTypeScope.AllTypes.Admits("anything-at-all").Should().BeTrue();
        PluginDeviceTypeScope.AllTypes.Admits(null).Should().BeTrue();
    }

    [Fact]
    public void NoTypes_sentinel_is_deny_all_not_all_types()
    {
        PluginDeviceTypeScope.NoTypes.IsAllTypes.Should().BeFalse();
        PluginDeviceTypeScope.NoTypes.Admits("climate").Should().BeFalse();
        PluginDeviceTypeScope.NoTypes.Admits("lock").Should().BeFalse();
        PluginDeviceTypeScope.NoTypes.Admits(null).Should().BeFalse();
        PluginDeviceTypeScope.NoTypes.AllowedTypes.Should().BeEmpty();
    }

    [Fact]
    public void Admits_normalizes_stored_lowercase_and_fails_closed()
    {
        var scope = PluginDeviceTypeScope.FromNames(new[] { "Climate" });
        scope.IsAllTypes.Should().BeFalse();
        scope.Admits("climate").Should().BeTrue();
        scope.Admits("CLIMATE").Should().BeTrue();
        scope.Admits("lock").Should().BeFalse();
        scope.Admits("not-a-type").Should().BeFalse();
        scope.Admits(null).Should().BeFalse();
    }

    [Fact]
    public void ToNames_round_trips_canonical_pascalcase()
    {
        var scope = PluginDeviceTypeScope.FromNames(new[] { "climate", "LOCK" });
        scope.ToNames().Should().BeEquivalentTo(new[] { "Climate", "Lock" });
    }
}
