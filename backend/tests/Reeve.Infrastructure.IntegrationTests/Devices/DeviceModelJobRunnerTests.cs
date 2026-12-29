using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelJobRunnerTests
{
    private readonly IDeviceModelRedescribeHandler handler = Substitute.For<IDeviceModelRedescribeHandler>();

    [Fact]
    public async Task A_redescribe_its_handler_did_not_end_is_failed_and_not_run_again()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = await EnqueueAsync(db);

        (await DrainAsync(Store(db))).Should().BeNull("no job waits");

        await handler.ReceivedWithAnyArgs(1).HandleAsync(default!, default);
        var ended = await ReadAsync(db, job.Id);
        ended.State.Should().Be(DeviceModelJobStates.Failed);
        ended.ResultReason.Should().Be("handler-failed");
    }

    [Fact]
    public async Task A_redescribe_its_handler_rescheduled_stays_queued()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = await EnqueueAsync(db);
        var store = Store(db);
        handler.HandleAsync(Arg.Any<DeviceModelJob>(), Arg.Any<CancellationToken>())
            .Returns(call => store.ScheduleRetryAsync(job.Id, call.Arg<DeviceModelJob>().Attempts, TimeSpan.FromSeconds(30), call.Arg<CancellationToken>()));

        var nextIn = await DrainAsync(store);

        await handler.ReceivedWithAnyArgs(1).HandleAsync(default!, default);
        (await ReadAsync(db, job.Id)).State.Should().Be(DeviceModelJobStates.Queued);
        nextIn.Should().BePositive().And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task An_expired_redescribe_is_failed_and_not_run()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var job = await EnqueueAsync(db);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE core.device_model_jobs SET attempts=1, result_reason='plugin-not-running', deadline=now()-interval '1 minute' WHERE id={job.Id}");

        await DrainAsync(Store(db));

        (await ReadAsync(db, job.Id)).State.Should().Be(DeviceModelJobStates.Failed);
        await handler.DidNotReceiveWithAnyArgs().HandleAsync(default!, default);
    }

    private static EfDeviceModelJobStore Store(ReeveDbContext db) => new(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);

    private static Task<DeviceModelJob> EnqueueAsync(ReeveDbContext db) => Store(db).EnqueueRedescribeAsync(
        Guid.NewGuid(), Guid.NewGuid(), "{}", Guid.NewGuid(), TimeSpan.FromMinutes(3), CancellationToken.None);

    private static Task<DeviceModelJob> ReadAsync(ReeveDbContext db, Guid id) =>
        db.DeviceModelJobs.AsNoTracking().SingleAsync(job => job.Id == id);

    private async Task<TimeSpan?> DrainAsync(EfDeviceModelJobStore store)
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IDeviceModelJobStore>(store).AddSingleton(handler)
            .BuildServiceProvider();
        return await new DeviceModelJobRunner(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<DeviceModelJobRunner>.Instance)
            .DrainAsync([DeviceModelJobKinds.Redescribe], CancellationToken.None);
    }
}
