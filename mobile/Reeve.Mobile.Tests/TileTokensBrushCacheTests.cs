using AwesomeAssertions;
using Microsoft.Maui.Graphics;
using Reeve.Mobile.Converters;

namespace Reeve.Mobile.Tests;

public sealed class TileTokensBrushCacheTests
{
    [Fact]
    public void Brush_returns_the_same_cached_instance_across_repeated_calls()
    {
        TileTokens.InvalidateCache();

        var first = TileTokens.Brush("Live");
        var second = TileTokens.Brush("Live");

        second.Should().BeSameAs(first,
            "repeated Convert calls for the same token+theme must reuse one cached SolidColorBrush, " +
            "not allocate a brand-new brush each time");
    }

    [Fact]
    public void Brush_caches_a_distinct_stable_instance_per_token()
    {
        TileTokens.InvalidateCache();

        var live = TileTokens.Brush("Live");
        var mut = TileTokens.Brush("Mut");

        mut.Should().NotBeSameAs(live, "each semantic token is cached under its own key");
        TileTokens.Brush("Mut").Should().BeSameAs(mut, "the per-token cache entry stays stable across calls");
        TileTokens.Brush("Live").Should().BeSameAs(live);
    }

    [Fact]
    public void InvalidateCache_forces_a_fresh_brush_on_the_next_call()
    {
        TileTokens.InvalidateCache();
        var before = TileTokens.Brush("Brand");

        TileTokens.InvalidateCache();
        var after = TileTokens.Brush("Brand");

        after.Should().NotBeSameAs(before,
            "a theme/palette change invalidates the cache so tiles re-resolve their brushes for the new theme");
    }
}
