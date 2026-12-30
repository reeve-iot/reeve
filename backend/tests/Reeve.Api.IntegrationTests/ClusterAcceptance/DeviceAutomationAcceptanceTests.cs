using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.IntegrationTests.ClusterHost.Automations;
using Reeve.Api.IntegrationTests.ClusterHost.Helpers;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class DeviceAutomationAcceptanceTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(30);
    private readonly HttpClient client = factory.CreateClient();

    public void Dispose() => client.Dispose();

    [Fact]
    [Trait("History", "FireOnce")]
    public async Task An_event_runs_once_on_whichever_replica_handles_it_and_a_distinct_event_right_after_runs_too()
    {
        await RunAsync(async () =>
        {
            var hosts = factory.Hosts;
            var device = await DeviceAsync("fire-once");
            var triggers = await AutomationAsync("fire-once", DeviceAutomationProbe.OnClick(device));

            for (var i = 0; i < hosts.Count; i++)
            {
                await DeviceAutomationProbe.ClickAsync(hosts[i], device, $"press-{i}");
            }

            (await DeviceAutomationProbe.SettledRunsAsync(hosts, triggers[0], hosts.Count, "each replica runs the event it handles"))
                .Should().Be(hosts.Count, "no replica runs an event a peer handled");

            await DeviceAutomationProbe.ClickAsync(hosts[0], device, "press-again");
            (await DeviceAutomationProbe.SettledRunsAsync(hosts, triggers[0], hosts.Count + 1, "the next event runs too"))
                .Should().Be(hosts.Count + 1);
        });
    }

    [Fact]
    [Trait("History", "CameraCooldown")]
    public async Task A_camera_minimum_interval_holds_across_replicas_and_the_next_detection_after_it_fires()
    {
        await RunAsync(async () =>
        {
            var (a, b, replicaWithoutTheMark) = await ThreeHostsAsync();
            var camera = await DeviceAsync("interval");
            var triggers = await AutomationAsync(
                "interval", DeviceAutomationProbe.OnMotion(camera, MinimumInterval), DeviceAutomationProbe.OnClick(camera));

            await AssertOnlyTheFirstDetectionRunsAsync([a, b], camera, triggers);

            await MoveTheStoredMarkBeforeTheIntervalAsync(triggers[0]);
            await DeviceAutomationProbe.StartMotionAsync(replicaWithoutTheMark, camera, "after-the-interval");
            (await DeviceAutomationProbe.SettledRunsAsync(factory.Hosts, triggers[0], 2, "the interval has passed, so the next detection fires"))
                .Should().Be(2);
        });
    }

    private async Task<(IServiceProvider A, IServiceProvider B, IServiceProvider C)> ThreeHostsAsync()
    {
        var (b, c) = await factory.PeersAsync();
        return (factory.Services, b.Services, c.Services);
    }

    private Task<Guid> DeviceAsync(string name) => HelpersAcrossReplicasTests.CreateDeviceAsync(factory, $"{name}-{Guid.NewGuid():N}");

    private async Task<Guid[]> AutomationAsync(string name, params CreateAutomationTriggerRequest[] requested)
    {
        var workflow = await DeviceAutomationProbe.CreateWorkflowAsync(client, name);
        var automation = await DeviceAutomationProbe.CreateAutomationAsync(client, name, workflow, requested);
        await Task.WhenAll(factory.Hosts.Select(host => factory.AwaitAppliedAsync(host)));
        return [.. requested.Select(request => automation.Triggers.Single(trigger => trigger.TriggerTypeId == request.TriggerTypeId).Id)];
    }

    private async Task AssertOnlyTheFirstDetectionRunsAsync(IReadOnlyList<IServiceProvider> hosts, Guid camera, Guid[] motionThenClick)
    {
        await DeviceAutomationProbe.StartMotionAsync(hosts[0], camera, "stretch-0");
        (await DeviceAutomationProbe.SettledRunsAsync(hosts, motionThenClick[0], 1, "the first detection takes the interval and fires"))
            .Should().Be(1);

        for (var i = 1; i < hosts.Count; i++)
        {
            await DeviceAutomationProbe.StartMotionAsync(hosts[i], camera, $"stretch-{i}");
            await DeviceAutomationProbe.ClickAsync(hosts[i], camera, $"after-stretch-{i}");
        }

        (await DeviceAutomationProbe.SettledRunsAsync(hosts, motionThenClick[1], hosts.Count - 1, "the peer has handled the click that followed its detection"))
            .Should().Be(hosts.Count - 1);
        (await DeviceAutomationProbe.SettledRunsAsync(hosts, motionThenClick[0], 1, "the first detection's run stays logged"))
            .Should().Be(1, "the peer sees a new stretch, and the interval the first one took refuses it");
    }

    private async Task MoveTheStoredMarkBeforeTheIntervalAsync(Guid trigger)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.Database.ExecuteSqlAsync(
                $"UPDATE automations.trigger_marks SET at_utc = at_utc - {MinimumInterval} WHERE trigger_id = {trigger}"))
            .Should().Be(1);
    }

    private async Task RunAsync(Func<Task> history)
    {
        await factory.ResetDatabaseAsync();
        await factory.PeersAsync();
        await factory.SeedHouseholdMemberAsync();
        Exception? failure = null;
        try
        {
            await history();
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await factory.RestoreFleetAsync(failure);
        }
    }
}
