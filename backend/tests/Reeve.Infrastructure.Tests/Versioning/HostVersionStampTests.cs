using System.Reflection;
using AwesomeAssertions;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Versioning;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Versioning;

public class HostVersionStampTests
{
    private static readonly SemVer MinShippedHostVersion = new(1, 0, 0);

    private static string? StampedInformationalVersion =>
        typeof(CompatibilityEnforcer).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    [Fact]
    public void Backend_assembly_declares_a_real_stamped_version()
    {
        var info = StampedInformationalVersion;

        SemVer.TryParse(info, out var version)
            .Should().BeTrue($"the backend assembly must carry a parseable semver, but was '{info}'");

        version.Should().BeGreaterThanOrEqualTo(MinShippedHostVersion,
            "the host must declare a stamped version of at least the first public release");
    }

    [Fact]
    public void Stamped_version_is_a_release_not_a_prerelease()
    {
        var info = StampedInformationalVersion;

        SemVer.TryParse(info, out var version)
            .Should().BeTrue($"the backend assembly must carry a parseable semver, but was '{info}'");
        version.Prerelease.Should().BeNullOrEmpty(
            $"the host version '{info}' must be a release, not a prerelease");
    }
}
