using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class BusinessEventStuckTests : IAsyncLifetime
{
    private BusinessEventsWorld world = null!;

    public async ValueTask InitializeAsync() => world = await BusinessEventsWorld.StartOnFakeTimeAsync();

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_failed_event_waits_longer_each_time_and_later_events_pass_it()
    {
        var stuck = new Fragile(1);
        world.Faults.Break(Domains.Second, 1);
        await world.RaiseAsync(stuck);

        var attempt = 0;
        foreach (var pause in new[] { 1, 5, 15, 60, 300, 300 }.Select(seconds => TimeSpan.FromSeconds(seconds)))
        {
            attempt++;
            await BusinessEventsWorld.WaitUntilAsync(async () => (await world.RowOfAsync(stuck))!.Attempts == attempt);
            var row = (await world.RowOfAsync(stuck))!;
            (row.NextAttemptAtUtc - world.Clock.GetUtcNow()).Should().Be(pause);
            row.FailingDomains.Should().Equal(Domains.Second);

            world.Clock.Advance(pause - TimeSpan.FromSeconds(1));
            await world.DeliveredMeanwhileAsync(attempt);
            (await world.RowOfAsync(stuck))!.Attempts.Should().Be(attempt);

            world.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        await BusinessEventsWorld.WaitUntilAsync(async () => (await world.RowOfAsync(stuck))!.Attempts == attempt + 1);
    }

    [Fact]
    public async Task A_domain_that_fails_for_a_while_is_named_by_an_alert_after_the_third_failure_until_it_works()
    {
        var stuck = new Fragile(1);
        world.Faults.Break(Domains.Second, 1);
        await world.RaiseAsync(stuck);

        await world.AttemptedAsync(stuck, 1);
        await world.DeliveredMeanwhileAsync(1);
        (await world.OpenAlertsAsync()).Should().BeEmpty();
        await world.AttemptedAsync(stuck, 2);
        await world.DeliveredMeanwhileAsync(2);
        (await world.OpenAlertsAsync()).Should().BeEmpty();
        await world.AttemptedAsync(stuck, 3);
        await world.DeliveredMeanwhileAsync(3);

        (await world.OpenAlertsAsync()).Should().ContainSingle()
            .Which.Should().Contain("'tests.fragile'").And.Contain($"'{Domains.Second}'").And.Contain(EventFaults.Reason);

        world.Faults.Mend(Domains.Second, 1);
        await world.GoneAsync(stuck);

        (await world.OpenAlertsAsync()).Should().BeEmpty();
        (await world.ReceiptsAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_handler_that_does_not_finish_in_time_is_rolled_back_and_the_event_is_tried_again()
    {
        var stalled = new Stalled(1);
        await world.RaiseAsync(stalled);
        await world.Stall.Entered.WaitAsync(TimeSpan.FromMinutes(1));

        world.Clock.Advance(BusinessEventInbox.HandlingLimit);
        await BusinessEventsWorld.WaitUntilAsync(async () => (await world.RowOfAsync(stalled))!.Attempts == 1);

        (await world.RowOfAsync(stalled))!.FailingDomains.Should().Equal(Domains.First);
        (await world.ReceiptsAsync()).Should().Be(0);
        (await world.RowOfAsync(new Echoed(1))).Should().BeNull();

        await world.GoneAsync(stalled);

        (await world.Recorder.NextAsync(1)).Should().Equal(new Seen(Domains.First, stalled));
        world.Recorder.SawNothingMore().Should().BeTrue();
    }

    [Fact]
    public async Task An_event_that_was_finished_elsewhere_while_it_failed_raises_no_alert()
    {
        var stuck = new Fragile(1);
        world.Faults.Break(Domains.Second, 1);
        await world.RaiseAsync(stuck);
        await world.AttemptedAsync(stuck, 2);
        await world.DeliveredMeanwhileAsync(1);
        world.Faults.AfterNextDeliveryTo(Domains.Second, () => FinishElsewhereAsync("tests.fragile"));

        await world.GoneAsync(stuck);
        await world.DeliveredMeanwhileAsync(2);

        (await world.OpenAlertsAsync()).Should().BeEmpty();
    }

    private async Task FinishElsewhereAsync(string type)
    {
        await using var db = BusinessEventsWorld.PlainContext(world.Cluster.ConnectionString);
        await db.Set<BusinessEventRow>().Where(row => row.Type == type).ExecuteDeleteAsync();
    }

    [Fact]
    public async Task The_alert_stays_while_another_event_of_the_kind_is_stuck_in_the_domain()
    {
        var one = new Fragile(1);
        var other = new Fragile(2);
        world.Faults.Break(Domains.Second, 1);
        world.Faults.Break(Domains.Second, 2);
        await world.RaiseAsync(one, other);
        await world.AttemptedAsync(one, 3);
        await world.AttemptedAsync(other, 3);
        await world.DeliveredMeanwhileAsync(1);

        world.Faults.Mend(Domains.Second, 1);
        await world.GoneAsync(one);

        (await world.OpenAlertsAsync()).Should().ContainSingle();

        world.Faults.Mend(Domains.Second, 2);
        await world.GoneAsync(other);

        (await world.OpenAlertsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_domain_that_works_again_loses_its_alert_while_another_still_fails()
    {
        var stuck = new Fragile(1);
        world.Faults.Break(Domains.First, 1);
        world.Faults.Break(Domains.Second, 1);
        await world.RaiseAsync(stuck);
        await world.AttemptedAsync(stuck, 3);
        await world.DeliveredMeanwhileAsync(1);
        (await world.OpenAlertsAsync()).Should().HaveCount(2);

        world.Faults.Mend(Domains.First, 1);
        await world.AttemptedAsync(stuck, 4);
        await world.DeliveredMeanwhileAsync(2);

        (await world.OpenAlertsAsync()).Should().ContainSingle().Which.Should().Contain($"'{Domains.Second}'");
    }

    [Fact]
    public async Task An_alert_that_could_not_be_raised_is_raised_by_the_next_attempt()
    {
        var stuck = new Fragile(1);
        world.Faults.Break(Domains.Second, 1);
        world.Faults.FailNextRaise();
        await world.RaiseAsync(stuck);

        await world.AttemptedAsync(stuck, 3);
        await world.DeliveredMeanwhileAsync(1);
        (await world.OpenAlertsAsync()).Should().BeEmpty();

        await world.AttemptedAsync(stuck, 4);
        await world.DeliveredMeanwhileAsync(2);

        (await world.OpenAlertsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task An_event_whose_alert_could_not_be_cleared_is_kept_until_it_is_and_holds_nobody_up()
    {
        var stuck = new Fragile(1);
        world.Faults.Break(Domains.Second, 1);
        await world.RaiseAsync(stuck);
        await world.AttemptedAsync(stuck, 3);
        await world.DeliveredMeanwhileAsync(1);

        world.Faults.FailNextClear();
        world.Faults.Mend(Domains.Second, 1);
        await world.AttemptedAsync(stuck, 4);
        await world.DeliveredMeanwhileAsync(2);

        (await world.OpenAlertsAsync()).Should().ContainSingle();

        await world.GoneAsync(stuck);

        (await world.OpenAlertsAsync()).Should().BeEmpty();
        var seen = await world.Recorder.NextAsync(6);
        seen.Where(item => item.Happened.Equals(stuck)).Select(item => item.Domain)
            .Should().BeEquivalentTo(Domains.First, Domains.Second);
    }

    [Fact]
    public async Task The_alert_survives_a_restart_of_every_replica_and_goes_when_the_domain_works()
    {
        var stuck = new Fragile(1);
        world.Faults.Break(Domains.Second, 1);
        await world.RaiseAsync(stuck);
        await world.AttemptedAsync(stuck, 3);
        await world.DeliveredMeanwhileAsync(1);

        await world.Cluster.StopAsync(world.Silo);
        await world.Cluster.AddSiloAsync();

        (await world.OpenAlertsAsync()).Should().ContainSingle();

        world.Faults.Mend(Domains.Second, 1);
        await world.GoneAsync(stuck);

        (await world.OpenAlertsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("SELECT")]
    [InlineData("DELETE")]
    public async Task A_failed_read_or_delete_of_the_dispatcher_is_tried_again(string command)
    {
        await world.Cluster.EnsureRunningAsync<IBusinessEventDispatcher>();
        await world.DeliveredMeanwhileAsync(1);
        world.Faults.Commands.Fail(command, 2);

        await world.RaiseAsync(new Noted(2));

        await world.SecondsPassUntilAsync(() => world.Faults.Commands.Matched >= 3);
        await BusinessEventsWorld.WaitUntilAsync(async () => await world.WaitingAsync() == 0);
    }

    [Fact]
    public async Task A_refused_wake_is_repeated_until_it_is_accepted()
    {
        await world.Cluster.EnsureRunningAsync<IBusinessEventDispatcher>();
        await world.DeliveredMeanwhileAsync(1);
        world.Faults.RefuseWakes();
        var accepted = world.Faults.AcceptedWakes;

        await world.RaiseAsync(new Noted(2));
        await world.SecondsPassUntilAsync(() => world.Faults.RefusedWakes >= 3);
        (await world.RowOfAsync(new Noted(2))).Should().NotBeNull();

        world.Faults.AcceptWakes();
        await world.SecondsPassUntilAsync(() => world.Faults.AcceptedWakes > accepted);

        await BusinessEventsWorld.WaitUntilAsync(async () => await world.WaitingAsync() == 0);
    }
}
