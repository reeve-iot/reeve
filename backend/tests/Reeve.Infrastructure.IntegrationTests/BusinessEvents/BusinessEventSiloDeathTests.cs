using AwesomeAssertions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BusinessEvents;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class BusinessEventSiloDeathTests : IAsyncLifetime
{
    private BusinessEventsWorld world = null!;

    public async ValueTask InitializeAsync() => world = await BusinessEventsWorld.StartOnFakeTimeAsync(silos: 2);

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_silo_that_dies_between_two_domains_leaves_each_of_them_done_exactly_once()
    {
        var split = new Split(1);
        await world.RaiseAsync(split);
        var holder = await world.Held.EnteredOn.WaitAsync(TimeSpan.FromMinutes(1));
        await BusinessEventsWorld.WaitUntilAsync(async () => await world.ReceiptsAsync() == 1);

        var killing = world.Cluster.KillAsync(world.Cluster.Silos.Single(silo => silo.Name == holder));
        world.Held.Abandon();
        await killing;
        await world.GoneAsync(split);

        var seen = await world.Recorder.NextAsync(2);
        seen.Should().BeEquivalentTo([new Seen(Domains.First, split), new Seen(Domains.Second, split)]);
        world.Recorder.SawNothingMore().Should().BeTrue();
        (await world.ReceiptsAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_event_of_a_replica_that_died_before_its_wake_is_delivered_by_the_remaining_one(bool dispatcherDies)
    {
        await world.Cluster.EnsureRunningAsync<IBusinessEventDispatcher>();
        await world.DeliveredMeanwhileAsync(1);
        await world.Recorder.NextAsync(2);
        var host = await world.DispatcherAddressAsync();
        var dying = world.Cluster.Silos.First(silo => silo.Address.Equals(host) == dispatcherDies);
        await StoreWithoutWakingAsync(new Noted(2));

        await world.Cluster.KillAsync(dying);
        await world.GoneAsync(new Noted(2));

        var seen = await world.Recorder.NextAsync(2);
        seen.Select(item => item.Domain).Should().BeEquivalentTo(Domains.First, Domains.Second);
    }

    private async Task StoreWithoutWakingAsync(Noted happened)
    {
        await using var db = BusinessEventsWorld.PlainContext(world.Cluster.ConnectionString);
        db.Add(new BusinessEventRow
        {
            Id = Guid.CreateVersion7(),
            Type = "tests.noted",
            Payload = BusinessEventRegistry.Write(happened),
            RaisedAtUtc = world.Clock.GetUtcNow(),
        });
        await db.SaveChangesAsync();
    }
}
