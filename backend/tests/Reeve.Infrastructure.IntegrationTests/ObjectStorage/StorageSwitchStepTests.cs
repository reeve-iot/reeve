using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ObjectStorage;

[Collection("InfrastructureIntegration")]
public sealed class StorageSwitchStepTests : IDisposable
{
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("payload");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly string _fsRoot;

    public StorageSwitchStepTests()
    {
        _fsRoot = Path.Combine(Path.GetTempPath(), "fs-switch-step", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_fsRoot);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_fsRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task A_started_switch_is_saved_before_its_run_is_asked_for_and_runs_on_the_replica_that_has_the_step()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_started_switch_is_saved_before_its_run_is_asked_for_and_runs_on_the_replica_that_has_the_step));
        await using var runner = ObjectStorageReplica.Build(db, _fsRoot);
        await using var other = ObjectStorageReplica.Build(db, _fsRoot);
        await other.PutAsync("before", Payload);
        other.Cluster.Grains.GetGrain<IMaintenanceGrain>(0).StartNowAsync("storage-switch").Returns(_ => runner.RunStepAsync());

        var id = await other.StartSwitchAsync("fs").WaitAsync(Limit);

        (await other.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);
        (await other.GetBackendStateAsync()).ActiveBackend.Should().Be("fs");
        (await other.GetAsync("before")).Should().Equal(Payload);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_switch_whose_run_could_not_be_asked_for_is_started_and_the_next_run_takes_it_up(bool withoutSilo)
    {
        using var db = await TestDbContextFactory.CreateAsync(
            nameof(A_switch_whose_run_could_not_be_asked_for_is_started_and_the_next_run_takes_it_up) + withoutSilo);
        await using var replica = ObjectStorageReplica.Build(db, _fsRoot);
        if (withoutSilo)
        {
            replica.Cluster.Grains.Throws(new WorkflowHostStartingException("no silo"));
        }
        else
        {
            replica.Cluster.Grains.GetGrain<IMaintenanceGrain>(0).StartNowAsync(default!).ThrowsAsyncForAnyArgs(new TimeoutException("gone"));
        }

        var id = await replica.StartSwitchAsync("fs");

        (await replica.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Pending);
        await replica.RunStepAsync().WaitAsync(Limit);
        (await replica.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);
    }

    [Fact]
    public async Task A_switch_left_open_by_a_stopped_run_is_taken_up_by_the_next_run_on_a_peer()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_switch_left_open_by_a_stopped_run_is_taken_up_by_the_next_run_on_a_peer));
        await using var a = ObjectStorageReplica.Build(db, _fsRoot);
        await using var b = ObjectStorageReplica.Build(db, _fsRoot);
        await a.PutAsync("before", Payload);
        var id = await a.StartSwitchAsync("fs");
        using var stop = new CancellationTokenSource();
        a.Hold.ArmReads();
        var stopped = a.RunStepAsync(stop.Token);
        await a.Hold.Entered.WaitAsync(Limit);
        await stop.CancelAsync();
        a.Hold.Release();
        await ((Func<Task>)(() => stopped)).Should().ThrowAsync<OperationCanceledException>();

        await b.RunStepAsync().WaitAsync(Limit);

        (await b.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);
        (await b.Fs.EnumerateAsync().Select(entry => entry.Key).ToListAsync()).Should().Equal("before");
    }

    [Fact]
    public async Task A_failed_switch_ends_the_run_without_an_error_and_does_not_run_again_by_itself()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_failed_switch_ends_the_run_without_an_error_and_does_not_run_again_by_itself));
        await using var replica = ObjectStorageReplica.Build(db, _fsRoot);
        replica.Peers.Add("attic", new ReplicaAnswer<StorageSwitchReadiness>.Gone());
        var id = await replica.StartSwitchAsync("fs");

        var outcome = await replica.RunStepAsync().WaitAsync(Limit);

        outcome.Should().BeOfType<StepOutcome.Done>().Which.Detail.Should().Contain("'attic'");
        var failed = await replica.RowAsync(id);
        failed.Status.Should().Be(ObjectStorageMigrationStatus.Failed);
        (await replica.RunStepAsync().WaitAsync(Limit)).Should().Be(new StepOutcome.Done());
        (await replica.RowAsync(id)).Should().BeEquivalentTo(failed);
    }

    [Fact]
    public async Task A_failed_switch_can_be_started_again()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_failed_switch_can_be_started_again));
        await using var replica = ObjectStorageReplica.Build(db, _fsRoot);
        await replica.InsertMigrationAsync(ObjectStorageMigrationStatus.Failed);

        var id = await replica.StartSwitchAsync("fs");
        await replica.RunStepAsync().WaitAsync(Limit);

        (await replica.StatusAsync(id)).Should().Be(ObjectStorageMigrationStatus.Done);
    }

    [Fact]
    public async Task A_database_that_cannot_be_read_fails_the_run()
    {
        using var db = await TestDbContextFactory.CreateAsync(nameof(A_database_that_cannot_be_read_fails_the_run));
        await using var replica = ObjectStorageReplica.Build(db, _fsRoot);
        await using var unreachable = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none").Options);

        var run = () => new StorageSwitchStep(unreachable, replica.Engine).RunAsync(CancellationToken.None);

        await run.Should().ThrowAsync<Exception>();
    }
}
