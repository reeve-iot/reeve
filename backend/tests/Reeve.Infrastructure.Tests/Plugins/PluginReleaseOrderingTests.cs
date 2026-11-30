using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginReleaseOrderingTests
{
    private static PluginRepositoryRelease Rel(string version, DateTimeOffset releasedAt)
        => new(Guid.NewGuid(), Guid.NewGuid(), version, releasedAt, "{}", "u",
            new string('a', 64), isYanked: false, DateTimeOffset.UnixEpoch);

    [Fact]
    public void PickLatest_HigherSemver_WinsOverLowerSemverWithNewerTimestamp()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var releases = new[]
        {
            Rel("2.7.5", t0.AddSeconds(2)),
            Rel("2.7.6", t0.AddSeconds(1)),
            Rel("1.7.0", t0.AddSeconds(3)),
        };

        PluginReleaseOrdering.PickLatest(releases)!.Version.Should().Be("2.7.6");
    }

    [Fact]
    public void OrderBySemverDesc_ParseableVersionsFirst_ThenSemverDesc()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var releases = new[] { Rel("not-a-semver", t0.AddSeconds(9)), Rel("2.7.6", t0), Rel("2.7.5", t0) };

        PluginReleaseOrdering.OrderBySemverDesc(releases).Select(r => r.Version)
            .Should().Equal("2.7.6", "2.7.5", "not-a-semver");
    }

    [Fact]
    public void OrderBySemverDesc_OnlyUnparseable_FallsBackToReleasedAtDesc_WithoutThrowing()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var releases = new[] { Rel("weird-a", t0.AddSeconds(1)), Rel("weird-b", t0.AddSeconds(2)) };

        PluginReleaseOrdering.OrderBySemverDesc(releases).First().Version.Should().Be("weird-b");
    }

    [Fact]
    public void PickLatest_PrereleaseSortsBelowSameCoreRelease()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var releases = new[] { Rel("2.8.0-rc1", t0.AddSeconds(5)), Rel("2.8.0", t0) };

        PluginReleaseOrdering.PickLatest(releases)!.Version.Should().Be("2.8.0");
    }

    [Fact]
    public void PickLatest_PrefersTheNewestStableReleaseOverAPrereleaseOfAHigherCore()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var releases = new[] { Rel("1.2.4-rc.1", t0.AddSeconds(5)), Rel("1.2.3", t0) };

        PluginReleaseOrdering.PickLatest(releases)!.Version.Should().Be("1.2.3");
    }

    [Fact]
    public void PickLatest_TakesTheNewestPrereleaseWhenNoStableReleaseExists()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var releases = new[] { Rel("1.2.4-rc.1", t0), Rel("1.2.4-rc.2", t0) };

        PluginReleaseOrdering.PickLatest(releases)!.Version.Should().Be("1.2.4-rc.2");
    }

    [Fact]
    public void PickLatest_EmptySet_ReturnsNull()
        => PluginReleaseOrdering.PickLatest(Array.Empty<PluginRepositoryRelease>()).Should().BeNull();
}
