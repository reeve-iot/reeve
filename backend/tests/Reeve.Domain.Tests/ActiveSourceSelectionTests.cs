using AwesomeAssertions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Tests;

public sealed class ActiveSourceSelectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);

    private sealed record Candidate(Guid Id, SourceHealth Health, int Priority) : IFailoverCandidate;

    [Fact]
    public void Picks_the_lowest_priority_source_that_is_not_offline()
    {
        var primary = new Candidate(Guid.NewGuid(), SourceHealth.Offline, 0);
        var second = new Candidate(Guid.NewGuid(), SourceHealth.Degraded, 2);
        var third = new Candidate(Guid.NewGuid(), SourceHealth.Online, 1);

        ActiveSourceSelection.Select([primary, second, third], FailoverPolicy.PreferPrimary, null)
            .Should().Be(third.Id);
    }

    [Fact]
    public void Sticky_keeps_the_last_active_source_while_it_is_healthy_and_falls_back_when_it_is_not()
    {
        var primary = new Candidate(Guid.NewGuid(), SourceHealth.Online, 0);
        var last = new Candidate(Guid.NewGuid(), SourceHealth.Online, 1);
        ActiveSourceSelection.Select([primary, last], FailoverPolicy.Sticky, last.Id).Should().Be(last.Id);

        var lastOffline = last with { Health = SourceHealth.Offline };
        ActiveSourceSelection.Select([primary, lastOffline], FailoverPolicy.Sticky, last.Id).Should().Be(primary.Id);
    }

    [Fact]
    public void PreferPrimary_ignores_the_last_active_source()
    {
        var primary = new Candidate(Guid.NewGuid(), SourceHealth.Online, 0);
        var last = new Candidate(Guid.NewGuid(), SourceHealth.Online, 1);

        ActiveSourceSelection.Select([primary, last], FailoverPolicy.PreferPrimary, last.Id).Should().Be(primary.Id);
    }

    [Fact]
    public void No_healthy_source_means_no_active_source_and_an_offline_device()
    {
        var only = new Candidate(Guid.NewGuid(), SourceHealth.Offline, 0);

        ActiveSourceSelection.Select([only], FailoverPolicy.PreferPrimary, null).Should().BeNull();
        ActiveSourceSelection.AvailabilityOf(null).Should().Be(DeviceAvailability.Offline);
    }

    [Fact]
    public void A_projection_and_the_aggregate_choose_the_same_active_source_and_availability()
    {
        var healths = Enum.GetValues<SourceHealth>();
        int[][] priorityOrders = [[0, 1, 2], [2, 0, 1], [1, 1, 0]];

        foreach (var priorities in priorityOrders)
        foreach (var policy in Enum.GetValues<FailoverPolicy>())
        foreach (var h0 in healths)
        foreach (var h1 in healths)
        foreach (var h2 in healths)
        {
            var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
            SourceHealth[] sourceHealths = [h0, h1, h2];
            foreach (var lastActive in new Guid?[] { null, ids[0], ids[1], ids[2] })
            {
                var sources = Enumerable.Range(0, 3)
                    .Select(i => DeviceSource.Hydrate(
                        ids[i], Guid.NewGuid(), $"ext-{i}", "Light", null, sourceHealths[i], Now, priorities[i], []))
                    .ToList();
                var device = LogicalDevice.Hydrate(
                    Guid.NewGuid(), "Light", "Lamp", null, policy, lastActive, sources, Now, Now);
                var projection = Enumerable.Range(0, 3)
                    .Select(i => new Candidate(ids[i], sourceHealths[i], priorities[i]))
                    .ToList();

                var selected = ActiveSourceSelection.Select(projection, policy, lastActive);

                var because = $"policy {policy}, priorities {string.Join(",", priorities)}, healths {h0}/{h1}/{h2}, last active {lastActive}";
                selected.Should().Be(device.ActiveSourceId, because);
                ActiveSourceSelection.AvailabilityOf(projection.FirstOrDefault(c => c.Id == selected)?.Health)
                    .Should().Be(device.Availability, because);
            }
        }
    }
}
