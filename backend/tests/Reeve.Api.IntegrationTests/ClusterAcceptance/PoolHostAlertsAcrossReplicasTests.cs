using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Alerts;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

[Collection("ClusterAcceptance")]
public sealed class PoolHostAlertsAcrossReplicasTests(ClusterAcceptanceFactory factory) : IDisposable
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public void Dispose() => AcceptanceIdentity.Set(defaultUserId);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_alert_raised_at_either_replica_reaches_the_pooled_alert_subscriber_of_the_type(bool atB)
    {
        await RunAsync($"pool-alert-{(atB ? "b" : "c")}", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            await rig.WaitConnectedEverywhereAsync(pool);
            var at = atB ? rig.B : rig.C;
            var message = atB ? "raised-at-b" : "raised-at-c";

            await Waits.UntilAsync(
                async () =>
                {
                    await at.Services.GetRequiredService<ISystemAlertBus>().PublishAsync(Alert(message));
                    return await AuditedAsync(rig, message);
                },
                "the subscriber in the pool received the alert raised at the replica and wrote its audit entry",
                PoolHostBounds.PoolStart);
        });
    }

    [Fact]
    public async Task An_alert_raised_between_the_loss_of_the_silo_and_its_return_is_delivered_after_the_pool_connects_again()
    {
        await RunAsync("pool-alert-silo-lost", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            await rig.WaitConnectedEverywhereAsync(pool);
            await rig.LoseSiloAsync(pool);

            await rig.B.Services.GetRequiredService<ISystemAlertBus>().PublishAsync(Alert("between-loss-and-return"));

            await Waits.UntilAsync(
                async () => await AuditedAsync(rig, "between-loss-and-return"),
                "the alert raised while the silo was away waits for the pool to connect again and the subscriber, activated again, receives it",
                PoolHostBounds.PoolStart);
        });
    }

    private static RepairsIssueRaisedEvent Alert(string message) => new(
        IssueId: Guid.NewGuid(),
        PluginInstanceId: Guid.NewGuid(),
        Code: "audit",
        Severity: "Error",
        Message: message,
        FixHint: null,
        RepairFlowId: null,
        RaisedAtUtc: DateTimeOffset.UtcNow);

    private static async Task<bool> AuditedAsync(PoolHostArrangement rig, string message)
    {
        await using var scope = rig.B.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.AuditEntries.AsNoTracking().AnyAsync(entry => entry.EventType == $"plugin/{PoolHostArrangement.PluginTypeId}/subscriber.{message}");
    }

    private async Task RunAsync(string name, Func<PoolHostArrangement, Task> history)
    {
        var rig = await PoolHostArrangement.StartAsync(factory, name);
        Exception? failure = null;
        try
        {
            await history(rig);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await rig.FinishAsync(failure);
        }
    }
}
