using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class LogicalDeviceSourceMappingTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid PluginInstanceId = Guid.NewGuid();

    [Fact]
    public async Task A_rename_broadcast_carries_the_state_derived_instant_not_the_source_row()
    {
        var dbName = $"{nameof(A_rename_broadcast_carries_the_state_derived_instant_not_the_source_row)}-{Guid.NewGuid():N}";
        var sourceRowLastSeen = Now - TimeSpan.FromDays(21);
        var stateLastSeen = Now - TimeSpan.FromSeconds(30);
        var deviceId = Guid.NewGuid();

        await using (var seed = await TestDbContextFactory.CreateAsync(dbName))
        {
            var source = new DeviceSource(PluginInstanceId, "ext-live", "Light", "1.0", sourceRowLastSeen);
            seed.LogicalDevices.Add(
                new LogicalDevice(deviceId, "Light", "Bulb", roomId: null, source, sourceRowLastSeen));
            await seed.SaveChangesAsync();
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, stateLastSeen, stateLastSeen));
            await seed.SaveChangesAsync();
        }

        await using var dbContext = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        LogicalDeviceChangedEvent? broadcast = null;
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        notifier
            .NotifyLogicalDeviceChangedAsync(Arg.Any<LogicalDeviceChangedEvent>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                broadcast = call.Arg<LogicalDeviceChangedEvent>();
                return Task.CompletedTask;
            });

        await CreateService(dbContext, notifier).RenameAsync(deviceId, "Bulb renamed");

        broadcast.Should().NotBeNull("the rename must broadcast");
        broadcast!.Snapshot.Sources.Single().LastHeardAtUtc.Should().Be(stateLastSeen,
            "the broadcast snapshot replaces the REST payload in the client cache, so it must publish the same state-derived instant the REST path does");
    }

    [Fact]
    public async Task A_merge_broadcast_carries_each_sources_own_state_derived_instant()
    {
        var dbName = $"{nameof(A_merge_broadcast_carries_each_sources_own_state_derived_instant)}-{Guid.NewGuid():N}";
        var sourceRowLastSeen = Now - TimeSpan.FromDays(21);
        var targetHeardAt = Now - TimeSpan.FromSeconds(30);
        var mergedHeardAt = Now - TimeSpan.FromSeconds(90);
        var targetId = Guid.NewGuid();
        var mergedAwayId = Guid.NewGuid();

        await using (var seed = await TestDbContextFactory.CreateAsync(dbName))
        {
            var targetSource = new DeviceSource(PluginInstanceId, "ext-target", "Light", "1.0", sourceRowLastSeen);
            seed.LogicalDevices.Add(
                new LogicalDevice(targetId, "Light", "Bulb", roomId: null, targetSource, sourceRowLastSeen));
            var mergedSource = new DeviceSource(PluginInstanceId, "ext-merged", "Light", "1.0", sourceRowLastSeen);
            seed.LogicalDevices.Add(
                new LogicalDevice(mergedAwayId, "Light", "Bulb duplicate", roomId: null, mergedSource, sourceRowLastSeen));
            await seed.SaveChangesAsync();

            seed.DeviceCurrentStates.Add(new DeviceCurrentState(targetSource.Id, null, targetHeardAt, targetHeardAt));
            seed.DeviceCurrentStates.Add(new DeviceCurrentState(mergedSource.Id, null, mergedHeardAt, mergedHeardAt));
            await seed.SaveChangesAsync();
        }

        await using var dbContext = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        LogicalDeviceChangedEvent? broadcast = null;
        var notifier = Substitute.For<ILogicalDeviceRealtimeNotifier>();
        notifier
            .NotifyLogicalDeviceChangedAsync(Arg.Any<LogicalDeviceChangedEvent>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                broadcast = call.Arg<LogicalDeviceChangedEvent>();
                return Task.CompletedTask;
            });

        await CreateService(dbContext, notifier).MergeAsync(targetId, mergedAwayId);

        await using var after = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        (await after.DeviceCurrentStates.CountAsync())
            .Should().Be(2, "a merge must not destroy the merged-in source's current-state row");

        broadcast.Should().NotBeNull("the merge must broadcast the surviving target");
        var sources = broadcast!.Snapshot.Sources;
        sources.Should().HaveCount(2, "both sources now live on the target");
        sources.Single(s => s.ExternalId == "ext-target").LastHeardAtUtc.Should().Be(targetHeardAt);
        sources.Single(s => s.ExternalId == "ext-merged").LastHeardAtUtc.Should().Be(mergedHeardAt,
            "a source carried over by the merge keeps its own state-derived instant");
    }

    [Fact]
    public async Task A_merge_keeps_the_state_row_even_when_it_was_already_tracked_in_the_scope()
    {
        var dbName = $"{nameof(A_merge_keeps_the_state_row_even_when_it_was_already_tracked_in_the_scope)}-{Guid.NewGuid():N}";
        var old = Now - TimeSpan.FromDays(21);
        var targetId = Guid.NewGuid();
        var mergedAwayId = Guid.NewGuid();
        Guid mergedSourceId;

        await using (var seed = await TestDbContextFactory.CreateAsync(dbName))
        {
            var targetSource = new DeviceSource(PluginInstanceId, "ext-target", "Light", "1.0", old);
            seed.LogicalDevices.Add(new LogicalDevice(targetId, "Light", "Bulb", roomId: null, targetSource, old));
            var mergedSource = new DeviceSource(PluginInstanceId, "ext-merged", "Light", "1.0", old);
            mergedSourceId = mergedSource.Id;
            seed.LogicalDevices.Add(
                new LogicalDevice(mergedAwayId, "Light", "Bulb duplicate", roomId: null, mergedSource, old));
            await seed.SaveChangesAsync();
            seed.DeviceCurrentStates.Add(
                new DeviceCurrentState(targetSource.Id, null, Now - TimeSpan.FromSeconds(30), Now - TimeSpan.FromSeconds(30)));
            seed.DeviceCurrentStates.Add(
                new DeviceCurrentState(mergedSource.Id, null, Now - TimeSpan.FromSeconds(90), Now - TimeSpan.FromSeconds(90)));
            await seed.SaveChangesAsync();
        }

        await using var dbContext = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);

        await dbContext.DeviceCurrentStates.ToListAsync();

        await CreateService(dbContext, Substitute.For<ILogicalDeviceRealtimeNotifier>())
            .MergeAsync(targetId, mergedAwayId);

        await using var after = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        (await after.DeviceSources.CountAsync())
            .Should().Be(2, "the merge re-parents both sources onto the target; neither is deleted");
        (await after.DeviceCurrentStates.AnyAsync(s => s.DeviceSourceId == mergedSourceId))
            .Should().BeTrue("the merged-in source keeps its state row no matter what else the scope had tracked");
    }

    private static LogicalDeviceService CreateService(
        ReeveDbContext dbContext,
        ILogicalDeviceRealtimeNotifier notifier)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);

        var userId = Guid.NewGuid();
        var currentUserAccessor = Substitute.For<ICurrentUserAccessor>();
        currentUserAccessor.UserId.Returns(userId);
        currentUserAccessor.Principal.Returns((ClaimsPrincipal?)null);

        var authorizationService = Substitute.For<IAuthorizationService>().SeeingEveryDevice();
        authorizationService.GetPermissionCodesAsync(userId, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyCollection<string>>(new[] { PermissionCodes.DevicesManage });

        return new LogicalDeviceService(
            dbContext,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            clock,
            notifier,
            NullLogger<LogicalDeviceService>.Instance,
            currentUserAccessor,
            authorizationService,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(dbContext), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>());
    }
}
