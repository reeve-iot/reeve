using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;
using Reeve.Workloads.EntityFrameworkCore;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadInstanceWriteRetryTests
{
    [Fact]
    public async Task A_group_write_reloads_every_row_after_a_lost_race_and_converges()
    {
        var databaseName = $"{nameof(A_group_write_reloads_every_row_after_a_lost_race_and_converges)}-{Guid.NewGuid():N}";
        await using var db = await TestDbContextFactory.CreateAsync(databaseName);
        var workloads = db.Workloads();
        var groupId = Guid.NewGuid();
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            var row = WorkloadInstance.Create(id, groupId, "acme.workloads", $"item-{id:N}", DateTimeOffset.UtcNow);
            row.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, DateTimeOffset.UtcNow);
            workloads.WorkloadInstances.Add(row);
        }
        await db.SaveAllAsync();

        var repository = new WorkloadInstanceRepository(workloads, Substitute.For<IWorkloadStatusRealtimeNotifier>());
        var raced = false;
        var act = () => WorkloadInstanceWriteRetry.ExecuteAsync(repository, ids, async () =>
        {
            var group = await repository.ListByPluginInstanceAsync(groupId);
            if (!raced)
            {
                raced = true;
                await using var peer = await TestDbContextFactory.CreateAsync(databaseName, ensureFresh: false, ensureCreated: false);
                var peerRows = peer.Workloads();
                foreach (var id in ids)
                {
                    var current = await peerRows.WorkloadInstances.SingleAsync(row => row.Id == id);
                    current.SetAppliedSpecHash($"peer-{id:N}", DateTimeOffset.UtcNow);
                    await peerRows.SaveChangesAsync();
                }
            }

            foreach (var row in group)
            {
                row.TransitionTo(WorkloadInstanceState.Suspended, WorkloadStateReason.SuspendedByHost, "Suspended by the host.", DateTimeOffset.UtcNow);
                await repository.UpdateAsync(row);
            }

            return true;
        }, CancellationToken.None);

        await act.Should().NotThrowAsync();

        var persisted = await workloads.WorkloadInstances.AsNoTracking().Where(row => ids.Contains(row.Id)).ToListAsync();
        persisted.Should().HaveCount(3).And.OnlyContain(row => row.State == WorkloadInstanceState.Suspended);
    }
}
