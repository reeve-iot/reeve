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
    public async Task A_pooled_alert_subscriber_whose_silo_was_lost_receives_the_next_alert_after_the_ensure_activated_it_again()
    {
        await RunAsync("pool-alert-silo-lost", async rig =>
        {
            var pool = await rig.CreatePoolAsync();
            await rig.InstallAsync();
            await rig.AssignAsync(rig.B, pool);
            await rig.WaitAssignedEverywhereAsync(pool);
            await rig.WaitConnectedEverywhereAsync(pool);
            await rig.LoseSiloAsync(pool);
            await rig.WaitConnectedEverywhereAsync(pool);

            await Waits.UntilAsync(
                async () =>
                {
                    await rig.B.Services.GetRequiredService<ISystemAlertBus>().PublishAsync(Alert("after-loss"));
                    return await AuditedAsync(rig, "after-loss");
                },
                "the subscriber is activated again in the new silo and receives the alert",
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
