using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Repositories.Sync;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories.Sync;

public sealed class RepositorySyncsTests
{
    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly IMaintenanceGrain maintenance = Substitute.For<IMaintenanceGrain>();
    private readonly IRepositorySyncGrain repository = Substitute.For<IRepositorySyncGrain>();

    public RepositorySyncsTests()
    {
        cluster.Grains.GetGrain<IMaintenanceGrain>(0).Returns(maintenance);
        cluster.Grains.GetGrain<IRepositorySyncGrain>(Arg.Any<string>()).Returns(repository);
        repository.SyncAsync(default, default).ReturnsForAnyArgs(new RepositorySyncResult.Failed("the host did not answer"));
    }

    [Theory]
    [InlineData(RepositorySyncTrigger.Requested, 1)]
    [InlineData(RepositorySyncTrigger.Scheduled, 0)]
    public async Task A_sync_somebody_asked_for_lets_the_catalogue_plan_its_retry(RepositorySyncTrigger trigger, int asked)
    {
        await Syncs().SyncAsync(RepositorySyncKind.Plugin, Guid.NewGuid(), null, trigger, CancellationToken.None);

        await maintenance.Received(asked).StartNowAsync(CatalogueStep.Name);
    }

    [Fact]
    public async Task A_sync_that_outlives_its_caller_lets_the_catalogue_plan_its_retry_when_it_ends()
    {
        var running = new TaskCompletionSource<RepositorySyncResult>();
        repository.SyncAsync(default, default).ReturnsForAnyArgs(running.Task);
        var asked = new TaskCompletionSource();
        maintenance.StartNowAsync(CatalogueStep.Name).Returns(_ =>
        {
            asked.SetResult();
            return Task.CompletedTask;
        });
        using var caller = new CancellationTokenSource();
        var sync = Syncs().SyncAsync(RepositorySyncKind.Plugin, Guid.NewGuid(), null, RepositorySyncTrigger.Requested, caller.Token);

        await caller.CancelAsync();
        await FluentActions.Awaiting(() => sync).Should().ThrowAsync<OperationCanceledException>();
        await maintenance.DidNotReceiveWithAnyArgs().StartNowAsync(default!);
        running.SetResult(new RepositorySyncResult.Failed("the host did not answer"));

        await asked.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_catalogue_that_does_not_answer_does_not_fail_the_sync()
    {
        maintenance.StartNowAsync(default!).ThrowsAsyncForAnyArgs(new TimeoutException("gone"));

        var result = await Syncs().SyncAsync(RepositorySyncKind.Plugin, Guid.NewGuid(), null, RepositorySyncTrigger.Requested, CancellationToken.None);

        result.Should().BeOfType<RepositorySyncResult.Failed>();
    }

    [Fact]
    public async Task Due_syncs_asked_for_before_the_silo_is_open_are_left_to_the_first_run()
    {
        var start = () => new RepositorySyncs(new BackendClusterGate(), NullLogger<RepositorySyncs>.Instance).StartDueAsync();

        await start.Should().NotThrowAsync();
    }

    private RepositorySyncs Syncs() => new(cluster, NullLogger<RepositorySyncs>.Instance);
}
