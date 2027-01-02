using Reeve.Tests.Shared.Fakes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Npgsql;
using Reeve.Application;
using Reeve.Application.Auditing;
using Reeve.Application.Scenes;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using Reeve.Tests.Shared;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class ConcurrencyConflictTests
{
    [Fact]
    public async Task Concurrency_RoomCreate_DuplicateName_ThrowsDuplicateResourceException()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(Concurrency_RoomCreate_DuplicateName_ThrowsDuplicateResourceException));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var authService = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        var service = new HouseholdService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authService, clock, Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(dbContext), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(dbContext));
        var userId = Guid.NewGuid();

        dbContext.Rooms.Add(new Room(Guid.NewGuid(), SeedIds.HomeId, "Duplicate Room", 1, null, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var action = async () => await service.CreateRoomAsync(
            userId, new CreateRoomRequest("Duplicate Room", 2, null));

        await action.Should().ThrowAsync<DuplicateResourceException>();
    }

    [Fact]
    public async Task Concurrency_RoomCreate_DuplicateMessage_DoesNotLeakSqlOrConstraintName()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(Concurrency_RoomCreate_DuplicateMessage_DoesNotLeakSqlOrConstraintName));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var authService = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        var service = new HouseholdService(dbContext, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authService, clock, Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(dbContext), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(dbContext));

        dbContext.Rooms.Add(new Room(Guid.NewGuid(), SeedIds.HomeId, "My Room", 1, null, clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var exception = await Record.ExceptionAsync(
            () => service.CreateRoomAsync(Guid.NewGuid(), new CreateRoomRequest("My Room", 2, null)));

        exception.Should().BeOfType<DuplicateResourceException>();
        exception!.Message.Should().NotContainAny("23505", "IX_rooms", "SqlState", "constraint", "duplicate key");
        exception.Message.Should().Contain("room");
    }

    [Fact]
    public async Task Concurrency_ConcurrentRoomCreates_SameNameProducesExactlyOneRowAndOneDuplicate()
    {
        using var db1 = TestDbContextFactory.Create(
            nameof(Concurrency_ConcurrentRoomCreates_SameNameProducesExactlyOneRowAndOneDuplicate));
        using var db2 = TestDbContextFactory.Create(
            nameof(Concurrency_ConcurrentRoomCreates_SameNameProducesExactlyOneRowAndOneDuplicate),
            ensureFresh: false,
            ensureCreated: false);

        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var authService1 = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        var authService2 = Substitute.For<Reeve.Application.Authorization.IAuthorizationService>();
        var svc1 = new HouseholdService(db1, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authService1, clock, Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(db1), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(db1));
        var svc2 = new HouseholdService(db2, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), authService2, clock, Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(db2), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(db2));
        var userId = Guid.NewGuid();

        var t1 = svc1.CreateRoomAsync(userId, new CreateRoomRequest("Race Room", 1, null));
        var t2 = svc2.CreateRoomAsync(userId, new CreateRoomRequest("Race Room", 2, null));

        var results = await Task.WhenAll(WrapTask(t1), WrapTask(t2));

        var successes = results.Where(r => r.IsSuccess).ToList();
        var failures = results.Where(r => !r.IsSuccess).ToList();

        successes.Should().HaveCount(1, "exactly one insert must win the race");
        failures.Should().HaveCount(1, "the loser must get DuplicateResourceException, not a 500");
        failures[0].Exception.Should().BeOfType<DuplicateResourceException>();

        var rowCount = await db1.Rooms.CountAsync(r => r.Name == "Race Room");
        rowCount.Should().Be(1, "the DB unique index must prevent duplicate rows");
    }

    [Fact]
    public async Task Conflict_SceneCreate_DuplicateName_ThrowsDuplicateResourceException()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(Conflict_SceneCreate_DuplicateName_ThrowsDuplicateResourceException));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        await service.CreateSceneAsync(userId, new CreateSceneRequest("Evening Mode", null, null, null, true, []));

        var action = async () => await service.CreateSceneAsync(
            userId, new CreateSceneRequest("Evening Mode", null, null, null, true, []));

        await action.Should().ThrowAsync<DuplicateResourceException>();
    }

    [Fact]
    public async Task Conflict_SceneCreate_DuplicateMessage_DoesNotLeakSqlOrConstraintName()
    {
        using var dbContext = TestDbContextFactory.Create(
            nameof(Conflict_SceneCreate_DuplicateMessage_DoesNotLeakSqlOrConstraintName));
        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var deviceService = Substitute.For<IDeviceService>();
        var auditWriter = Substitute.For<IAuditWriter>();
        var service = new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, deviceService, auditWriter, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var userId = Guid.NewGuid();
        dbContext.SeedUser(userId);

        await service.CreateSceneAsync(userId, new CreateSceneRequest("My Scene", null, null, null, true, []));

        var exception = await Record.ExceptionAsync(
            () => service.CreateSceneAsync(userId, new CreateSceneRequest("My Scene", null, null, null, true, [])));

        exception.Should().BeOfType<DuplicateResourceException>();
        exception!.Message.Should().NotContainAny("23505", "IX_scenes", "SqlState", "constraint", "duplicate key");
        exception.Message.Should().Contain("scene");
    }

    [Fact]
    public async Task Conflict_SceneDoubleSubmit_ProducesOneRowAndOneDuplicate()
    {
        using var db1 = TestDbContextFactory.Create(
            nameof(Conflict_SceneDoubleSubmit_ProducesOneRowAndOneDuplicate));
        using var db2 = TestDbContextFactory.Create(
            nameof(Conflict_SceneDoubleSubmit_ProducesOneRowAndOneDuplicate),
            ensureFresh: false,
            ensureCreated: false);

        var clock = new TestClock(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        db1.SeedUser(userId);

        var svc1 = new SceneService(db1, StoredViews.Devices(db1), StoredViews.HeldObjects(db1), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(), findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
        var svc2 = new SceneService(db2, StoredViews.Devices(db2), StoredViews.HeldObjects(db2), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(), findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());

        var t1 = svc1.CreateSceneAsync(userId, new CreateSceneRequest("Party Mode", null, null, null, true, []));
        var t2 = svc2.CreateSceneAsync(userId, new CreateSceneRequest("Party Mode", null, null, null, true, []));

        var results = await Task.WhenAll(WrapTask(t1), WrapTask(t2));

        results.Where(r => r.IsSuccess).Should().HaveCount(1);
        results.Where(r => !r.IsSuccess).Should().HaveCount(1);
        results.Where(r => !r.IsSuccess).Single().Exception.Should().BeOfType<DuplicateResourceException>();

        var rowCount = await db1.Scenes.CountAsync(s => s.Name == "Party Mode");
        rowCount.Should().Be(1);
    }

    private static async Task<(bool IsSuccess, Exception? Exception)> WrapTask(Task task)
    {
        try
        {
            await task;
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex);
        }
    }

    private static async Task<(bool IsSuccess, Exception? Exception)> WrapTask<T>(Task<T> task)
    {
        try
        {
            await task;
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex);
        }
    }
}
