using AwesomeAssertions;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Tests;

public sealed class FavouritesWidgetCacheGuardTests
{
    private static readonly DateTimeOffset CapturedAt = new(2026, 7, 24, 21, 2, 0, TimeSpan.Zero);

    [Fact]
    public void A_signed_out_read_evicts_even_when_the_cache_is_perfectly_fresh()
    {
        var decision = FavouritesWidgetCachePolicy.Decide(
            isAuthenticated: false,
            hasCache: true,
            CapturedAt,
            CapturedAt.AddMinutes(1));

        decision.Should().Be(
            FavouritesCacheDecision.Evict,
            "a fresh cache is the DANGEROUS case on a signed-out phone, not the safe one — its cells carry the "
            + "previous user's device names");
    }

    [Fact]
    public void A_signed_out_read_evicts_at_every_age_including_the_instant_it_was_captured()
    {
        foreach (var age in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(1), WidgetRefresh.StaleAfter.Divide(2) })
        {
            FavouritesWidgetCachePolicy
                .Decide(isAuthenticated: false, hasCache: true, CapturedAt, CapturedAt + age)
                .Should().Be(FavouritesCacheDecision.Evict, $"age {age} must not buy a signed-out read a cache hit");
        }
    }

    [Fact]
    public void A_signed_out_read_with_nothing_cached_still_evicts_rather_than_refreshing()
    {
        FavouritesWidgetCachePolicy
            .Decide(isAuthenticated: false, hasCache: false, DateTimeOffset.MinValue, CapturedAt)
            .Should().Be(FavouritesCacheDecision.Evict);
    }

    [Fact]
    public void An_authenticated_read_inside_the_horizon_still_serves_the_cache()
    {
        FavouritesWidgetCachePolicy
            .Decide(isAuthenticated: true, hasCache: true, CapturedAt, CapturedAt + WidgetRefresh.StaleAfter.Divide(2))
            .Should().Be(FavouritesCacheDecision.ServeCache);
    }

    [Fact]
    public void An_authenticated_read_at_or_past_the_horizon_refreshes()
    {
        FavouritesWidgetCachePolicy
            .Decide(isAuthenticated: true, hasCache: true, CapturedAt, CapturedAt + WidgetRefresh.StaleAfter)
            .Should().Be(FavouritesCacheDecision.Refresh, "the horizon is exclusive — StaleAfter old is stale");

        FavouritesWidgetCachePolicy
            .Decide(isAuthenticated: true, hasCache: false, DateTimeOffset.MinValue, CapturedAt)
            .Should().Be(FavouritesCacheDecision.Refresh);
    }

    [Fact]
    public void The_snapshot_an_evicted_read_renders_carries_no_device_name()
    {
        var signedOut = FavouritesWidgetSnapshot.SignedOut();

        signedOut.IsSignedOut.Should().BeTrue();
        signedOut.Cells.Should().NotBeEmpty().And.OnlyContain(cell => cell.IsSignInPrompt);
        signedOut.Cells.Should().NotBeEmpty().And.OnlyContain(cell => cell.Name == FavouritesWidgetSnapshot.SignedOutMessage);
        signedOut.Cells.Should().NotBeEmpty().And.OnlyContain(cell => cell.DeviceId == Guid.Empty && cell.TargetId == string.Empty);
        signedOut.Cells.Should().NotBeEmpty().And.OnlyContain(cell => cell.StatusLine == string.Empty);
    }
}
