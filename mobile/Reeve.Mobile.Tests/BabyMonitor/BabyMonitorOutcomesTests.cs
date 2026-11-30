using AwesomeAssertions;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class BabyMonitorOutcomesTests
{
    private const BabyMonitorEndpoint Any = BabyMonitorEndpoint.Heartbeat;

    [Fact]
    public void No_status_at_all_is_a_network_failure() =>
        BabyMonitorOutcomes.Classify(Any, null, null).Should().Be(ApiOutcomeKind.NetworkFailure);

    [Theory]
    [InlineData(200)]
    [InlineData(201)]
    [InlineData(202)]
    [InlineData(204)]
    public void Any_2xx_is_ok(int status) =>
        BabyMonitorOutcomes.Classify(Any, status, null).Should().Be(ApiOutcomeKind.Ok);

    [Theory]
    [InlineData(null)]
    [InlineData("baby-monitor-disabled")]
    [InlineData("something-else")]
    public void A_401_is_unauthorized_whatever_it_says(string? code) =>
        BabyMonitorOutcomes.Classify(Any, 401, code).Should().Be(ApiOutcomeKind.Unauthorized);

    [Theory]
    [InlineData(409, "baby-monitor-disabled", ApiOutcomeKind.Disabled)]
    [InlineData(404, "baby-monitor-session-unknown", ApiOutcomeKind.SessionUnknown)]
    [InlineData(403, "baby-monitor-access-revoked", ApiOutcomeKind.AccessRevoked)]
    [InlineData(409, "baby-monitor-session-limit", ApiOutcomeKind.SessionLimit)]
    [InlineData(409, "baby-monitor-episode-not-current", ApiOutcomeKind.EpisodeNotCurrent)]
    [InlineData(429, null, ApiOutcomeKind.RateLimited)]
    [InlineData(429, "whatever", ApiOutcomeKind.RateLimited)]
    [InlineData(500, null, ApiOutcomeKind.Unavailable)]
    [InlineData(503, "baby-monitor-unavailable", ApiOutcomeKind.Unavailable)]
    [InlineData(400, null, ApiOutcomeKind.OtherFailure)]
    [InlineData(405, null, ApiOutcomeKind.OtherFailure)]
    [InlineData(403, null, ApiOutcomeKind.OtherFailure)]
    public void A_named_answer_maps_to_its_outcome_on_every_endpoint(int status, string? code, ApiOutcomeKind expected)
    {
        foreach (var endpoint in Enum.GetValues<BabyMonitorEndpoint>())
        {
            BabyMonitorOutcomes.Classify(endpoint, status, code).Should().Be(expected, $"on {endpoint}");
        }
    }

    [Theory]
    [InlineData(BabyMonitorEndpoint.Mine)]
    [InlineData(BabyMonitorEndpoint.StartSession)]
    [InlineData(BabyMonitorEndpoint.State)]
    [InlineData(BabyMonitorEndpoint.Acknowledge)]
    public void A_code_less_404_on_a_profile_bound_route_means_the_profile_is_gone(BabyMonitorEndpoint endpoint)
    {
        BabyMonitorOutcomes.Classify(endpoint, 404, null).Should().Be(ApiOutcomeKind.ProfileGone);
        BabyMonitorOutcomes.Classify(endpoint, 404, "not-a-known-code").Should().Be(ApiOutcomeKind.ProfileGone);
    }

    [Theory]
    [InlineData(BabyMonitorEndpoint.Heartbeat)]
    [InlineData(BabyMonitorEndpoint.EndSession)]
    [InlineData(BabyMonitorEndpoint.TestAlert)]
    public void A_code_less_404_on_a_session_route_stays_a_loud_failure(BabyMonitorEndpoint endpoint) =>
        BabyMonitorOutcomes.Classify(endpoint, 404, null).Should().Be(ApiOutcomeKind.OtherFailure);

    [Theory]
    [InlineData(409, "no-such-code")]
    [InlineData(409, null)]
    [InlineData(403, "baby-monitor-disabled")]
    [InlineData(404, "baby-monitor-disabled")]
    public void A_code_on_the_wrong_status_is_not_a_stop(int status, string? code) =>
        BabyMonitorOutcomes.Classify(BabyMonitorEndpoint.Heartbeat, status, code).Should().Be(ApiOutcomeKind.OtherFailure);

    [Fact]
    public void A_session_unknown_answer_wins_over_the_profile_gone_reading_on_a_profile_bound_route() =>
        BabyMonitorOutcomes.Classify(BabyMonitorEndpoint.State, 404, "baby-monitor-session-unknown").Should().Be(ApiOutcomeKind.SessionUnknown);
}
