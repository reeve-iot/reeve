using AwesomeAssertions;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.EntityFrameworkCore;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadInstanceRepositoryNotifierTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);

    private static WorkloadInstance NewInstance()
        => WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "zwave-js", Now);

    private static async Task<(WorkloadInstanceRepository repo, SpyNotifier notifier)> SeedAsync(
        ReeveDbContext db, WorkloadInstance instance)
    {
        var notifier = new SpyNotifier();
        var repo = new WorkloadInstanceRepository(WorkloadsTestContext.For(db), notifier);
        await repo.AddAsync(instance);
        notifier.Notified.Should().BeEmpty("AddAsync is not a state transition");
        return (repo, notifier);
    }

    [Fact]
    public async Task UpdateAsync_fires_notifier_when_state_changed()
    {
        var instance = NewInstance();
        await using var db = await TestDbContextFactory.CreateAsync();
        var (repo, notifier) = await SeedAsync(db, instance);

        instance.TransitionTo(
            WorkloadInstanceState.Deploying,
            WorkloadStateReason.Provisioning,
            "provisioning",
            Now.AddMinutes(1));
        await repo.UpdateAsync(instance);

        notifier.Notified.Should().ContainSingle()
            .Which.Id.Should().Be(instance.Id);
        notifier.Notified.Single().State.Should().Be(WorkloadInstanceState.Deploying);
    }

    [Fact]
    public async Task UpdateAsync_fires_notifier_when_only_state_message_changed()
    {
        var instance = NewInstance();
        await using var db = await TestDbContextFactory.CreateAsync();
        var (repo, notifier) = await SeedAsync(db, instance);

        instance.TransitionTo(
            WorkloadInstanceState.PendingConfiguration,
            WorkloadStateReason.ConfigRequired,
            "awaiting operator configuration",
            Now.AddMinutes(1));
        await repo.UpdateAsync(instance);

        notifier.Notified.Should().ContainSingle()
            .Which.StateMessage.Should().Be("awaiting operator configuration");
    }

    [Fact]
    public async Task UpdateAsync_fires_notifier_when_only_state_reason_changed()
    {
        var instance = NewInstance();
        await using var db = await TestDbContextFactory.CreateAsync();
        var (repo, notifier) = await SeedAsync(db, instance);

        instance.TransitionTo(
            WorkloadInstanceState.PendingConfiguration,
            WorkloadStateReason.ResumedByHost,
            null,
            Now.AddMinutes(1));
        await repo.UpdateAsync(instance);

        notifier.Notified.Should().ContainSingle("a reason-only change is a real status change on the wire")
            .Which.StateReason.Should().Be(WorkloadStateReason.ResumedByHost);
    }

    [Fact]
    public async Task DeleteAsync_fires_a_terminal_notification_so_the_ui_can_drop_the_row()
    {
        var instance = NewInstance();
        await using var db = await TestDbContextFactory.CreateAsync();
        var (repo, notifier) = await SeedAsync(db, instance);

        instance.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, Now.AddMinutes(2));
        await repo.UpdateAsync(instance);
        notifier.Notified.Clear();

        await repo.DeleteAsync(instance);

        notifier.Notified.Should().ContainSingle("DeleteAsync must emit a terminal status event")
            .Which.Id.Should().Be(instance.Id);
    }

    [Fact]
    public async Task UpdateAsync_does_not_fire_when_state_message_and_reason_unchanged()
    {
        var instance = NewInstance();
        await using var db = await TestDbContextFactory.CreateAsync();
        var (repo, notifier) = await SeedAsync(db, instance);

        instance.SetDesiredSpecHash("sha256:abc", Now.AddMinutes(1));
        await repo.UpdateAsync(instance);

        notifier.Notified.Should().BeEmpty("a spec-hash-only update is not a status change");
    }

    [Fact]
    public async Task UpdateAsync_does_not_fire_on_repeated_identical_update()
    {
        var instance = NewInstance();
        await using var db = await TestDbContextFactory.CreateAsync();
        var (repo, notifier) = await SeedAsync(db, instance);

        instance.TransitionTo(
            WorkloadInstanceState.PendingConfiguration,
            WorkloadStateReason.ConfigRequired,
            "configuration required",
            Now.AddMinutes(1));
        await repo.UpdateAsync(instance);
        notifier.Notified.Should().HaveCount(1);

        await repo.UpdateAsync(instance);
        notifier.Notified.Should().HaveCount(1, "a no-op re-persist must not spam the notifier");
    }

    private sealed class SpyNotifier : IWorkloadStatusRealtimeNotifier
    {
        public List<WorkloadInstance> Notified { get; } = [];

        public Task NotifyStatusChangedAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
        {
            Notified.Add(instance);
            return Task.CompletedTask;
        }
    }
}
