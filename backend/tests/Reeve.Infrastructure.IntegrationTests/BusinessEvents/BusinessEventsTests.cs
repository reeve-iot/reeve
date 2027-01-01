using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.BusinessEvents;
using static Reeve.Infrastructure.IntegrationTests.Changes.ChangeInterceptorTests;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class BusinessEventsTests : IAsyncLifetime
{
    private BusinessEventsWorld world = null!;

    public async ValueTask InitializeAsync() => world = await BusinessEventsWorld.StartAsync();

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_stored_event_reaches_every_following_domain_and_is_deleted_with_its_receipts()
    {
        await world.RaiseAsync(new Noted(1));

        var seen = await world.Recorder.NextAsync(2);

        seen.Should().BeEquivalentTo([new Seen(Domains.First, new Noted(1)), new Seen(Domains.Second, new Noted(1))]);
        await world.AllFinishedAsync();
        (await world.ReceiptsAsync()).Should().Be(0);
        world.Recorder.SawNothingMore().Should().BeTrue();
    }

    [Fact]
    public async Task Events_of_one_change_in_a_transaction_are_delivered_in_the_order_of_raising()
    {
        await world.ChangeAsync(async (db, events) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            events.Raise(db, new Noted(1));
            await db.SaveChangesAsync();
            events.Raise(db, new Noted(2));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        });

        var seen = await world.Recorder.NextAsync(4);

        seen.Where(item => item.Domain == Domains.First).Select(item => item.Happened)
            .Should().Equal(new Noted(1), new Noted(2));
        await world.AllFinishedAsync();
    }

    [Fact]
    public async Task An_event_raised_by_a_follower_reaches_its_own_followers()
    {
        await world.RaiseAsync(new Noted(EchoesNoted.Loud));

        var seen = await world.Recorder.NextAsync(3);

        seen.Should().ContainEquivalentOf(new Seen(Domains.Second, new Echoed(EchoesNoted.Loud)));
        await world.AllFinishedAsync();
    }

    [Fact]
    public async Task An_event_nobody_follows_is_deleted()
    {
        await world.RaiseAsync(new Unheard(1));

        await world.AllFinishedAsync();

        world.Recorder.SawNothingMore().Should().BeTrue();
    }

    [Fact]
    public async Task A_rolled_back_change_leaves_no_event()
    {
        await world.ChangeAsync(async (db, events) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            events.Raise(db, new Noted(1));
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        });
        (await world.WaitingAsync()).Should().Be(0);

        await world.RaiseAsync(new Noted(2));

        var seen = await world.Recorder.NextAsync(2);
        seen.Select(item => item.Happened).Should().AllBeEquivalentTo(new Noted(2));
    }

    [Fact]
    public async Task A_direct_event_reaches_the_followers_without_a_row_or_a_receipt()
    {
        await world.RaiseAsync(new Glanced(1));

        var seen = await world.Recorder.NextAsync(2);

        seen.Select(item => item.Domain).Should().BeEquivalentTo(Domains.First, Domains.Second);
        (await world.WaitingAsync()).Should().Be(0);
        (await world.ReceiptsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_direct_event_of_a_rolled_back_change_reaches_nobody()
    {
        await world.ChangeAsync(async (db, events) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            events.Raise(db, new Glanced(1));
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        });

        await world.RaiseAsync(new Glanced(2));

        var seen = await world.Recorder.NextAsync(2);
        seen.Select(item => item.Happened).Should().AllBeEquivalentTo(new Glanced(2));
        world.Recorder.SawNothingMore().Should().BeTrue();
    }

    [Fact]
    public async Task A_direct_event_of_a_change_with_an_unknown_outcome_is_not_published()
    {
        var change = () => world.ChangeAsync(new LostAnswer(), async (db, events) =>
        {
            events.Raise(db, new Glanced(1));
            events.Raise(db, new Noted(1));
            await db.SaveChangesAsync();
        });
        await change.Should().ThrowAsync<DbUpdateException>();

        await world.RaiseAsync(new Glanced(2));

        var seen = await world.Recorder.NextAsync(4);
        seen.Select(item => item.Happened).Should().BeEquivalentTo<object>(
            [new Noted(1), new Noted(1), new Glanced(2), new Glanced(2)]);
        await world.AllFinishedAsync();
        world.Recorder.SawNothingMore().Should().BeTrue();
    }

    [Fact]
    public async Task The_reason_of_a_handler_reaches_a_publisher_on_another_replica()
    {
        await using var replicas = await BusinessEventsWorld.StartOnFakeTimeAsync(silos: 2);
        replicas.Faults.Break(Domains.Second, 1);
        var envelope = new BusinessEventEnvelope(
            Guid.CreateVersion7(), "tests.fragile", BusinessEventRegistry.Write(new Fragile(1)), BusinessEventDelivery.Direct);

        foreach (var silo in replicas.Cluster.Silos)
        {
            var delivery = () => BusinessEventChannel.Writer<BusinessEventEnvelope>(silo.Services).Publish(envelope);

            var failure = (await delivery.Should().ThrowAsync<AggregateException>())
                .Which.Flatten().InnerExceptions.Should().ContainSingle()
                .Which.Should().BeOfType<BusinessEventDeliveryException>().Subject;
            failure.Domain.Should().Be(Domains.Second);
            failure.Message.Should().Be(EventFaults.Reason);
        }
    }

    [Fact]
    public async Task A_second_delivery_writes_nothing()
    {
        var envelope = await StoreWithoutWakingAsync(new Noted(EchoesNoted.Loud), "tests.noted");

        await world.PublishAsync(envelope);
        await world.PublishAsync(envelope);

        var seen = await world.Recorder.NextAsync(3);

        seen.Should().BeEquivalentTo(
        [
            new Seen(Domains.First, new Noted(EchoesNoted.Loud)),
            new Seen(Domains.Second, new Noted(EchoesNoted.Loud)),
            new Seen(Domains.Second, new Echoed(EchoesNoted.Loud)),
        ]);
        await world.AllFinishedAsync();
        world.Recorder.SawNothingMore().Should().BeTrue();
    }

    [Fact]
    public async Task A_delivery_of_a_finished_event_does_nothing()
    {
        var envelope = new BusinessEventEnvelope(
            Guid.CreateVersion7(), "tests.noted", BusinessEventRegistry.Write(new Noted(1)), BusinessEventDelivery.Stored);

        await world.PublishAsync(envelope);

        world.Recorder.SawNothingMore().Should().BeTrue();
        (await world.ReceiptsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Actions_registered_for_after_the_commit_run_after_it()
    {
        await world.RaiseAsync(new Committed(1));

        (await world.Recorder.ReceiptsAfterCommitAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_handler_that_commits_by_itself_fails_the_delivery()
    {
        var envelope = new BusinessEventEnvelope(
            Guid.CreateVersion7(), "tests.seized", BusinessEventRegistry.Write(new Seized(1)), BusinessEventDelivery.Direct);

        var delivery = () => world.PublishAsync(envelope);

        (await delivery.Should().ThrowAsync<AggregateException>())
            .Which.Flatten().InnerExceptions.Should().ContainSingle()
            .Which.Message.Should().Contain("ended the transaction of the delivery");
    }

    [Fact]
    public async Task An_item_of_another_type_fails_the_delivery()
    {
        var delivery = () => world.PublishAsync("not an envelope");

        await delivery.Should().ThrowAsync<AggregateException>();
        world.Recorder.SawNothingMore().Should().BeTrue();
    }

    [Fact]
    public async Task A_payload_of_another_shape_fails_the_delivery()
    {
        var envelope = new BusinessEventEnvelope(
            Guid.CreateVersion7(), "tests.glanced", "{\"other\":1}", BusinessEventDelivery.Direct);

        var delivery = () => world.PublishAsync(envelope);

        await delivery.Should().ThrowAsync<AggregateException>();
        world.Recorder.SawNothingMore().Should().BeTrue();
    }

    private async Task<BusinessEventEnvelope> StoreWithoutWakingAsync<TEvent>(TEvent happened, string type)
    {
        var row = new BusinessEventRow
        {
            Id = Guid.CreateVersion7(),
            Type = type,
            Payload = BusinessEventRegistry.Write(happened),
            RaisedAtUtc = DateTimeOffset.UtcNow,
        };
        await using var db = BusinessEventsWorld.PlainContext(world.Cluster.ConnectionString);
        db.Add(row);
        await db.SaveChangesAsync();
        return new BusinessEventEnvelope(row.Id, row.Type, row.Payload, BusinessEventDelivery.Stored);
    }
}
