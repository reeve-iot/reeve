using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orleans;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.DemoContent;
using Reeve.Infrastructure.Tests.Cluster.Mutex;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DemoModeContentHostedServiceTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider time = new();
    private readonly FakePhase phase = new(ReplicaPhase.Serving);
    private readonly IDemoContentGrain grain = Substitute.For<IDemoContentGrain>();
    private readonly ServiceProvider services;

    public DemoModeContentHostedServiceTests()
    {
        var database = Guid.NewGuid().ToString("N");
        services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        grain.StartAsync(Arg.Any<DemoContentTarget>()).Returns(DemoContentRun.Start(time.GetUtcNow()));
    }

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task Without_demo_mode_nothing_is_started()
    {
        await RunToEndAsync(Service(enabled: false));

        grain.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Demo_mode_starts_a_run_for_the_demo_home_with_the_administrator_as_the_owner_of_the_workflows()
    {
        var administratorId = Guid.NewGuid();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.Users.Add(new User(administratorId, "admin", "Admin", "admin@example.com", UserStatus.Active, true));
            await db.SaveChangesAsync();
        }

        await RunToEndAsync(Service());

        await grain.Received(1).StartAsync(new DemoContentTarget(
            DemoSeed.DemoIds.DemoHomeId, DemoSeed.DemoIds.DemoUserId, administratorId, ManageFavorites: true));
    }

    [Fact]
    public async Task A_home_that_was_seeded_is_not_seeded_again()
    {
        grain.GetLatestAsync().Returns(DemoContentRun.Start(time.GetUtcNow()).Ended(DemoSeedResult.Seeded(4), time.GetUtcNow()));

        await RunToEndAsync(Service());

        await grain.DidNotReceiveWithAnyArgs().StartAsync(default!);
    }

    [Fact]
    public async Task A_run_that_failed_before_the_restart_is_started_again()
    {
        grain.GetLatestAsync().Returns(DemoContentRun.Start(time.GetUtcNow()).Interrupted(time.GetUtcNow()));

        await RunToEndAsync(Service());

        await grain.ReceivedWithAnyArgs(1).StartAsync(default!);
    }

    [Fact]
    public async Task The_start_is_tried_again_until_the_grain_answers()
    {
        var refused = 0;
        grain.GetLatestAsync().Returns(_ =>
            Interlocked.Increment(ref refused) <= 2 ? throw new TimeoutException("the grain does not answer") : Task.FromResult<DemoContentRun?>(null));
        var service = Service();

        await service.StartAsync(CancellationToken.None);
        await Spin.UntilAsync(() =>
        {
            time.Advance(DemoModeContentHostedService.RetryDelay);
            return service.ExecuteTask!.IsCompleted;
        });

        await service.ExecuteTask!;
        await grain.ReceivedWithAnyArgs(1).StartAsync(default!);
    }

    [Fact]
    public async Task A_stop_ends_the_retries_quietly()
    {
        grain.GetLatestAsync().ThrowsAsync(new TimeoutException("the grain does not answer"));
        var service = Service();
        await service.StartAsync(CancellationToken.None);
        await Spin.UntilAsync(() => grain.ReceivedCalls().Any());

        await service.StopAsync(CancellationToken.None).WaitAsync(Bound);

        service.ExecuteTask!.Status.Should().Be(TaskStatus.RanToCompletion);
    }

    [Fact]
    public async Task A_replica_asks_for_the_run_only_once_it_serves()
    {
        phase.Set(ReplicaPhase.Starting);
        var service = Service();
        await service.StartAsync(CancellationToken.None);
        await Spin.UntilAsync(() => phase.Waiting > 0);
        grain.ReceivedCalls().Should().BeEmpty();

        phase.Set(ReplicaPhase.Serving);

        await service.ExecuteTask!.WaitAsync(Bound);
        await grain.ReceivedWithAnyArgs(1).StartAsync(default!);
    }

    private static async Task RunToEndAsync(DemoModeContentHostedService service)
    {
        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(Bound);
    }

    private DemoModeContentHostedService Service(bool enabled = true)
    {
        var grains = Substitute.For<IGrainFactory>();
        grains.GetGrain<IDemoContentGrain>(IDemoContentGrain.Home, null).Returns(grain);
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.Returns(grains);
        return new DemoModeContentHostedService(
            services.GetRequiredService<IServiceScopeFactory>(),
            cluster,
            phase,
            time,
            Options.Create(new DemoModeOptions { Enabled = enabled }),
            NullLogger<DemoModeContentHostedService>.Instance);
    }
}
