using AwesomeAssertions;
using Reeve.PluginAbstractions;

namespace Reeve.Domain.Tests;

public sealed class PluginPermissionsTests
{
    [Theory]
    [InlineData("devices.read")]
    [InlineData("devices.control")]
    [InlineData("scenes.control")]
    [InlineData("settings")]
    [InlineData("oauth.client")]
    [InlineData("http.outbound")]
    [InlineData("mqtt.outbound")]
    [InlineData("cache")]
    [InlineData("storage")]
    [InlineData("plugins.invoke")]
    [InlineData("users.push")]
    [InlineData("http.endpoints")]
    [InlineData("workloads.deploy")]
    [InlineData("workloads.command")]
    public void IsKnown_accepts_every_canonical_code(string code) =>
        PluginPermissions.IsKnown(code).Should().BeTrue();

    [Theory]
    [InlineData("OAuth")]
    [InlineData("DEVICES.READ")]
    [InlineData("filesystem.write")]
    [InlineData("mqtt")]
    [InlineData(" mqtt.outbound")]
    [InlineData("")]
    public void IsKnown_rejects_unknown_or_miscased_codes(string code) =>
        PluginPermissions.IsKnown(code).Should().BeFalse();
}
