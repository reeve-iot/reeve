using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class AutoUpdateMatcherTests
{
    [Fact]
    public void Permits_WithModeNone_ReturnsFalse()
    {
        var result = AutoUpdateMatcher.Permits(PluginAutoUpdateMode.None, "1.0.0", "1.0.1");
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("1.0.1", "1.0.0")]
    [InlineData("2.0.0", "1.9.9")]
    public void Permits_WithEqualOrOlderCandidate_ReturnsFalse(string baseline, string candidate)
    {
        var result = AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestPatch, baseline, candidate);
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("1.0")]
    [InlineData("1.0.0.0")]
    [InlineData("1.0.-1")]
    public void Permits_WithInvalidBaseline_ReturnsFalse(string baseline)
    {
        var result = AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestPatch, baseline, "1.0.5");
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("1.0")]
    [InlineData("1.0.0.0")]
    public void Permits_WithInvalidCandidate_ReturnsFalse(string candidate)
    {
        var result = AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestPatch, "1.0.0", candidate);
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("1.0.0", "1.0.99")]
    [InlineData("1.5.3", "1.5.10")]
    [InlineData("v1.0.0", "v1.0.1")]
    [InlineData("V2.3.4", "V2.3.5")]
    [InlineData("1.0.0-alpha", "1.0.1-beta")]
    [InlineData("1.0.0+build123", "1.0.1+build456")]
    [InlineData("1.0.0", "1.0.1+build.123")]
    [InlineData("1.0.0", "1.0.1+20240101")]
    public void Permits_WithFollowLatestPatch_AllowsPatchBumps(string baseline, string candidate)
    {
        var result = AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestPatch, baseline, candidate);
        result.Should().BeTrue();
    }

    [Theory]
    [InlineData("1.0.0", "1.1.0")]
    [InlineData("1.0.0", "2.0.0")]
    [InlineData("1.5.0", "1.6.0")]
    [InlineData("1.5.3", "1.6.0")]
    public void Permits_WithFollowLatestPatch_RejectsMinorOrMajor(string baseline, string candidate)
    {
        var result = AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestPatch, baseline, candidate);
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("1.0.0", "1.1.0")]
    [InlineData("1.0.0", "1.9.9")]
    [InlineData("1.5.3", "1.6.0")]
    [InlineData("2.0.0", "2.3.5")]
    [InlineData("v1.0.0", "v1.5.0")]
    [InlineData("V2.3.4", "V2.5.1")]
    public void Permits_WithFollowLatestMinor_AllowsMinorAndPatch(string baseline, string candidate)
    {
        var result = AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestMinor, baseline, candidate);
        result.Should().BeTrue();
    }

    [Theory]
    [InlineData("1.0.0", "2.0.0")]
    [InlineData("1.5.3", "2.0.0")]
    [InlineData("2.3.4", "3.0.0")]
    public void Permits_WithFollowLatestMinor_RejectsMajor(string baseline, string candidate)
    {
        var result = AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestMinor, baseline, candidate);
        result.Should().BeFalse();
    }

    [Fact]
    public void PickBestCandidate_WithModeNone_ReturnsNull()
    {
        var candidates = new[] { "1.0.1", "1.0.2", "1.0.3" };
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.None, "1.0.0", candidates);
        result.Should().BeNull();
    }

    [Fact]
    public void PickBestCandidate_WithNoCandidates_ReturnsNull()
    {
        var candidates = Array.Empty<string>();
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestPatch, "1.0.0", candidates);
        result.Should().BeNull();
    }

    [Fact]
    public void PickBestCandidate_WithFollowLatestPatch_SelectsHighestPatch()
    {
        var candidates = new[] { "1.0.2", "1.0.1", "1.0.5", "1.0.3" };
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestPatch, "1.0.0", candidates);
        result.Should().Be("1.0.5");
    }

    [Fact]
    public void PickBestCandidate_WithFollowLatestPatch_FiltersOutIncompatibleVersions()
    {
        var candidates = new[] { "1.0.5", "1.1.0", "2.0.0", "1.0.3" };
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestPatch, "1.0.0", candidates);
        result.Should().Be("1.0.5");
    }

    [Fact]
    public void PickBestCandidate_WithFollowLatestPatch_IgnoresInvalidVersions()
    {
        var candidates = new[] { "1.0.5", "invalid", "1.0.3", "1.0" };
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestPatch, "1.0.0", candidates);
        result.Should().Be("1.0.5");
    }

    [Fact]
    public void PickBestCandidate_WithFollowLatestMinor_SelectsHighestMinor()
    {
        var candidates = new[] { "1.5.0", "1.2.3", "1.7.1", "1.1.0" };
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestMinor, "1.0.0", candidates);
        result.Should().Be("1.7.1");
    }

    [Fact]
    public void PickBestCandidate_WithFollowLatestMinor_FiltersOutMajor()
    {
        var candidates = new[] { "1.5.0", "2.0.0", "1.3.2", "3.0.0" };
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestMinor, "1.0.0", candidates);
        result.Should().Be("1.5.0");
    }

    [Fact]
    public void PickBestCandidate_WithFollowLatestMinor_PrefersHigherPatchAtSameMinor()
    {
        var candidates = new[] { "1.5.1", "1.5.3", "1.4.9", "1.5.2" };
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestMinor, "1.0.0", candidates);
        result.Should().Be("1.5.3");
    }

    [Fact]
    public void PickBestCandidate_WithVersionsWithLeadingV_ResolvesCorrectly()
    {
        var candidates = new[] { "v1.0.5", "v1.0.3", "v1.0.1" };
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestPatch, "v1.0.0", candidates);
        result.Should().Be("v1.0.5");
    }

    [Fact]
    public void PickBestCandidate_AllCandidatesInvalid_ReturnsNull()
    {
        var candidates = new[] { "invalid", "also-invalid", "not-semver" };
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestPatch, "1.0.0", candidates);
        result.Should().BeNull();
    }

    [Fact]
    public void PickBestCandidate_AllCandidatesOlderThanBaseline_ReturnsNull()
    {
        var candidates = new[] { "1.0.0", "0.9.9", "0.8.0" };
        var result = AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestPatch, "1.0.0", candidates);
        result.Should().BeNull();
    }

    [Theory]
    [InlineData("1.0.0", 1, 0, 0)]
    [InlineData("0.0.0", 0, 0, 0)]
    [InlineData("10.20.300", 10, 20, 300)]
    [InlineData("v1.0.0", 1, 0, 0)]
    [InlineData("V2.3.4", 2, 3, 4)]
    [InlineData("1.0.0-alpha", 1, 0, 0)]
    [InlineData("1.0.0+build", 1, 0, 0)]
    [InlineData("1.0.0-rc1+build123", 1, 0, 0)]
    public void TryParse_ValidSemver_Parses(string version, int expectedMajor, int expectedMinor, int expectedPatch)
    {
        var success = AutoUpdateMatcher.TryParse(version, out var parsed);
        success.Should().BeTrue();
        parsed.Major.Should().Be(expectedMajor);
        parsed.Minor.Should().Be(expectedMinor);
        parsed.Patch.Should().Be(expectedPatch);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("1.0")]
    [InlineData("1")]
    [InlineData("1.0.0.0")]
    [InlineData("invalid")]
    [InlineData("1.0.-1")]
    [InlineData("a.b.c")]
    public void TryParse_InvalidSemver_Fails(string? version)
    {
        var success = AutoUpdateMatcher.TryParse(version, out var parsed);
        success.Should().BeFalse();
        parsed.Should().Be(default(AutoUpdateMatcher.SemVer));
    }

    [Theory]
    [InlineData(2, 0, 0, 1, 0, 0)]
    [InlineData(1, 1, 0, 1, 0, 0)]
    [InlineData(1, 0, 1, 1, 0, 0)]
    [InlineData(2, 3, 4, 2, 3, 3)]
    public void Compare_WithGreaterLeft_ReturnsPositive(int lMaj, int lMin, int lPat, int rMaj, int rMin, int rPat)
    {
        var left = new AutoUpdateMatcher.SemVer(lMaj, lMin, lPat);
        var right = new AutoUpdateMatcher.SemVer(rMaj, rMin, rPat);
        var result = AutoUpdateMatcher.Compare(left, right);
        result.Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData(1, 0, 0, 2, 0, 0)]
    [InlineData(1, 0, 0, 1, 1, 0)]
    [InlineData(1, 0, 0, 1, 0, 1)]
    [InlineData(1, 2, 3, 2, 3, 4)]
    public void Compare_WithSmallerLeft_ReturnsNegative(int lMaj, int lMin, int lPat, int rMaj, int rMin, int rPat)
    {
        var left = new AutoUpdateMatcher.SemVer(lMaj, lMin, lPat);
        var right = new AutoUpdateMatcher.SemVer(rMaj, rMin, rPat);
        var result = AutoUpdateMatcher.Compare(left, right);
        result.Should().BeLessThan(0);
    }

    [Theory]
    [InlineData(1, 0, 0, 1, 0, 0)]
    [InlineData(2, 3, 4, 2, 3, 4)]
    [InlineData(0, 0, 0, 0, 0, 0)]
    public void Compare_WithEqual_ReturnsZero(int lMaj, int lMin, int lPat, int rMaj, int rMin, int rPat)
    {
        var left = new AutoUpdateMatcher.SemVer(lMaj, lMin, lPat);
        var right = new AutoUpdateMatcher.SemVer(rMaj, rMin, rPat);
        var result = AutoUpdateMatcher.Compare(left, right);
        result.Should().Be(0);
    }

    [Fact]
    public void Compare_PrereleaseRanksBelowReleaseCore()
    {
        var releaseCore = AutoUpdateMatcher.TryParse("1.0.0", out var rc) ? rc : default;
        var prerelease = AutoUpdateMatcher.TryParse("1.0.0-rc1", out var pr) ? pr : default;

        AutoUpdateMatcher.Compare(prerelease, releaseCore).Should().BeLessThan(0,
            "1.0.0-rc1 must sort below 1.0.0");
        AutoUpdateMatcher.Compare(releaseCore, prerelease).Should().BeGreaterThan(0,
            "1.0.0 must sort above 1.0.0-rc1");
    }

    [Fact]
    public void Compare_BuildMetadataDoesNotAffectPrecedence()
    {
        var plain = AutoUpdateMatcher.TryParse("1.0.0", out var p) ? p : default;
        var withBuild = AutoUpdateMatcher.TryParse("1.0.0+build.99", out var b) ? b : default;

        AutoUpdateMatcher.Compare(plain, withBuild).Should().Be(0);
    }

    [Fact]
    public void Permits_DoesNotDowngradeStableToPrereleaseOfSameCore()
    {
        AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestPatch, "1.0.0", "1.0.0-rc1")
            .Should().BeFalse("a prerelease of the same core is a downgrade, not an upgrade");
        AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestMinor, "1.0.0", "1.0.0-rc1")
            .Should().BeFalse();
    }

    [Fact]
    public void PickBestCandidate_DoesNotSelectPrereleaseOfInstalledCore()
    {
        var candidates = new[] { "1.0.0-rc1", "1.0.0-rc2", "1.0.0" };
        var result = AutoUpdateMatcher.PickBestCandidate(
            PluginAutoUpdateMode.FollowLatestPatch, "1.0.0", candidates);
        result.Should().BeNull(
            "the only candidates at-or-above the stable install are prereleases of the same core (downgrades)");
    }

    [Fact]
    public void Permits_RefusesPrereleaseOfHigherCoreOverStableBaseline()
    {
        AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestPatch, "1.2.3", "1.2.4-rc.1")
            .Should().BeFalse("a stable install is never auto-upgraded onto a pre-release");
        AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestMinor, "1.2.3", "1.3.0-rc.1")
            .Should().BeFalse();
        AutoUpdateMatcher.PickBestCandidate(PluginAutoUpdateMode.FollowLatestPatch, "1.2.3", new[] { "1.2.4-rc.1", "1.2.4" })
            .Should().Be("1.2.4");
    }

    [Fact]
    public void Permits_AllowsPrereleaseBaselineToMoveToHigherPrereleaseOrRelease()
    {
        AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestPatch, "1.2.4-rc.1", "1.2.4-rc.2")
            .Should().BeTrue();
        AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestPatch, "1.2.4-rc.1", "1.2.4")
            .Should().BeTrue();
    }

    [Fact]
    public void Higher_PrefersAnInstalledVersionThatOutranTheStoredBaseline()
    {
        AutoUpdateMatcher.Higher("2.69.0", "3.8.0").Should().Be("3.8.0");

        AutoUpdateMatcher.Permits(PluginAutoUpdateMode.FollowLatestMinor, "2.69.0", "3.9.0")
            .Should().BeFalse("the stored baseline is a major behind, which is the bug");
        AutoUpdateMatcher.Permits(
            PluginAutoUpdateMode.FollowLatestMinor, AutoUpdateMatcher.Higher("2.69.0", "3.8.0"), "3.9.0")
            .Should().BeTrue("against what is actually installed, 3.9.0 is the next minor");
    }

    [Fact]
    public void Higher_KeepsAStoredBaselineThatSitsAboveTheInstall()
    {
        AutoUpdateMatcher.Higher("3.9.0", "3.8.0").Should().Be("3.9.0");

        AutoUpdateMatcher.Permits(
            PluginAutoUpdateMode.FollowLatestMinor, AutoUpdateMatcher.Higher("3.9.0", "3.8.0"), "3.9.0")
            .Should().BeFalse("the rejected version must not come back");
    }

    [Fact]
    public void Higher_OnEqualVersionsReturnsTheStoredBaseline()
        => AutoUpdateMatcher.Higher("3.8.0", "3.8.0").Should().Be("3.8.0");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-version")]
    [InlineData("3.8")]
    public void Higher_FallsBackToTheStoredBaselineWhenTheInstallIsUnreadable(string? installed)
        => AutoUpdateMatcher.Higher("2.69.0", installed).Should().Be("2.69.0");

    [Fact]
    public void Higher_FallsBackToTheInstallWhenTheStoredBaselineIsUnreadable()
        => AutoUpdateMatcher.Higher("not-a-version", "3.8.0").Should().Be("3.8.0");

    [Theory]
    [InlineData("3.9.0", "3.9.0-rc1", "3.9.0")]
    [InlineData("3.8.0", "3.9.0-rc1", "3.9.0-rc1")]
    public void Higher_RanksPrereleasesTheSameWayCompareDoes(string baseline, string installed, string expected)
        => AutoUpdateMatcher.Higher(baseline, installed).Should().Be(expected);

    [Theory]
    [InlineData(PluginAutoUpdateMode.FollowLatestMinor, "3.10.0", "4.0.0", "4.0.0")]
    [InlineData(PluginAutoUpdateMode.FollowLatestMinor, "4.1.0", "4.0.0", "4.1.0")]
    [InlineData(PluginAutoUpdateMode.FollowLatestMinor, "4.1.0", "3.10.0", "3.10.0")]
    [InlineData(PluginAutoUpdateMode.FollowLatestPatch, "4.1.2", "4.1.1", "4.1.2")]
    [InlineData(PluginAutoUpdateMode.FollowLatestPatch, "4.1.2", "4.0.5", "4.0.5")]
    [InlineData(PluginAutoUpdateMode.None, "4.1.0", "4.0.0", "4.0.0")]
    [InlineData(PluginAutoUpdateMode.FollowLatestMinor, "4.1.0", "not-a-version", "4.1.0")]
    [InlineData(PluginAutoUpdateMode.FollowLatestMinor, "not-a-version", "4.0.0", "4.0.0")]
    public void BaselineAfterInstall_FollowsTheLineTheOperatorRuns(
        PluginAutoUpdateMode mode, string baseline, string installed, string expected)
        => AutoUpdateMatcher.BaselineAfterInstall(mode, baseline, installed).Should().Be(expected);
}
