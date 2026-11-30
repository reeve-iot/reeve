using AwesomeAssertions;
using Reeve.PluginAbstractions;

namespace Reeve.Domain.Tests;

public sealed class PluginHostScopeTests
{
    [Theory]
    [MemberData(nameof(EmptyTokenSets))]
    public void FromTokens_empty_or_null_is_DenyAll(IEnumerable<string>? tokens)
    {
        var scope = PluginHostScope.FromTokens(tokens);
        scope.AllowAnyHost.Should().BeFalse("empty egress grant must fail closed, not open");
        scope.Tokens.Should().BeEmpty();
    }

    public static IEnumerable<object?[]> EmptyTokenSets()
    {
        yield return new object?[] { null };
        yield return new object?[] { Array.Empty<string>() };
        yield return new object?[] { new[] { "", "   " } };
    }

    [Fact]
    public void DenyAll_sentinel_has_no_tokens()
    {
        PluginHostScope.DenyAll.AllowAnyHost.Should().BeFalse();
        PluginHostScope.DenyAll.Tokens.Should().BeEmpty();
    }

    [Fact]
    public void FromTokens_sole_star_is_AllowAnyHost_and_drops_sentinel_from_Tokens()
    {
        var scope = PluginHostScope.FromTokens(new[] { "*" });
        scope.AllowAnyHost.Should().BeTrue();
        scope.Tokens.Should().BeEmpty("the '*' sentinel is not a host pattern");
    }

    [Fact]
    public void FromTokens_specific_tokens_are_carried_raw_and_deduped()
    {
        var scope = PluginHostScope.FromTokens(new[] { "api.spotify.com", " *.spotify.com ", "api.spotify.com" });
        scope.AllowAnyHost.Should().BeFalse();
        scope.Tokens.Should().BeEquivalentTo(new[] { "api.spotify.com", "*.spotify.com" });
    }

    [Fact]
    public void Clamp_intersects_raw_tokens()
    {
        var scope = PluginHostScope.Clamp(
            new[] { "api.spotify.com", "evil.example.com" }, new[] { "api.spotify.com", "*.spotify.com" });
        scope.AllowAnyHost.Should().BeFalse();
        scope.Tokens.Should().BeEquivalentTo(new[] { "api.spotify.com" });
    }

    [Fact]
    public void Clamp_empty_intersection_is_DenyAll()
    {
        var scope = PluginHostScope.Clamp(new[] { "a.example.com" }, new[] { "b.example.com" });
        scope.AllowAnyHost.Should().BeFalse();
        scope.Tokens.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(DenyClampSides))]
    public void Clamp_with_empty_side_is_DenyAll(string[]? granted, string[]? requested)
    {
        var scope = PluginHostScope.Clamp(granted, requested);
        scope.AllowAnyHost.Should().BeFalse();
        scope.Tokens.Should().BeEmpty();
    }

    public static IEnumerable<object?[]> DenyClampSides()
    {
        yield return new object?[] { null, new[] { "a.example.com" } };
        yield return new object?[] { Array.Empty<string>(), new[] { "a.example.com" } };
        yield return new object?[] { new[] { "a.example.com" }, null };
        yield return new object?[] { new[] { "a.example.com" }, Array.Empty<string>() };
    }

    [Fact]
    public void Clamp_star_survives_only_when_in_both_sides()
    {
        PluginHostScope.Clamp(new[] { "*" }, new[] { "*" }).AllowAnyHost.Should().BeTrue();

        var grantedStarOnly = PluginHostScope.Clamp(new[] { "*" }, new[] { "api.spotify.com" });
        grantedStarOnly.AllowAnyHost.Should().BeFalse();
        grantedStarOnly.Tokens.Should().BeEmpty();

        var requestedStar = PluginHostScope.Clamp(new[] { "api.spotify.com" }, new[] { "*" });
        requestedStar.AllowAnyHost.Should().BeFalse();
        requestedStar.Tokens.Should().BeEmpty();
    }

    [Fact]
    public void PluginEgressNotAllowedException_carries_host()
    {
        var ex = new PluginEgressNotAllowedException("evil.example.com");
        ex.Host.Should().Be("evil.example.com");
        ex.Message.Should().Contain("evil.example.com");
    }

    [Fact]
    public void Clamp_is_case_insensitive_on_host_tokens()
    {
        var scope = PluginHostScope.Clamp(new[] { "API.Spotify.com" }, new[] { "api.spotify.com" });
        scope.AllowAnyHost.Should().BeFalse();
        scope.Tokens.Should().ContainSingle("the case-variant token survives the intersection");
    }

    [Fact]
    public void FromTokens_dedup_is_case_insensitive()
    {
        var scope = PluginHostScope.FromTokens(new[] { "api.Spotify.com", "API.SPOTIFY.COM" });
        scope.AllowAnyHost.Should().BeFalse();
        scope.Tokens.Should().ContainSingle("case-variant duplicates collapse to one token");
    }
}
