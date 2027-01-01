using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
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

        await CreateService(dbContext)
            .MergeAsync(targetId, mergedAwayId);

        await using var after = await TestDbContextFactory.CreateAsync(dbName, ensureFresh: false);
        (await after.DeviceSources.CountAsync())
            .Should().Be(2, "the merge re-parents both sources onto the target; neither is deleted");
        (await after.DeviceCurrentStates.AnyAsync(s => s.DeviceSourceId == mergedSourceId))
            .Should().BeTrue("the merged-in source keeps its state row no matter what else the scope had tracked");
    }

    private static LogicalDeviceService CreateService(ReeveDbContext dbContext)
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
            NullLogger<LogicalDeviceService>.Instance,
            currentUserAccessor,
            authorizationService,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(dbContext));
    }
}
