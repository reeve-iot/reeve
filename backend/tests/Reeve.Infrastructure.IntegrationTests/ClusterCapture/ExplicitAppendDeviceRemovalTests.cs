using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Integrations;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class ExplicitAppendDeviceRemovalTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly DateTimeOffset Moment = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Removing_a_device_appends_its_attached_helper_beside_the_device()
    {
        var (device, helper, _) = await SeedDeviceWithHelperAsync();

        var entries = await world.CapturedByServicesAsync(sp =>
        {
            Permit(sp);
            return sp.GetRequiredService<ILogicalDeviceService>().RemoveAsync(device);
        });

        AssertRemoved(entries, device, helper);
    }

    [Fact]
    public async Task Merging_a_device_away_appends_the_helper_it_moves_to_the_target()
    {
        var (absorbed, helper, _) = await SeedDeviceWithHelperAsync();
        var (target, _, _) = await SeedDeviceWithHelperAsync();

        var entries = await world.CapturedByServicesAsync(sp =>
        {
            Permit(sp);
            return sp.GetRequiredService<ILogicalDeviceService>().MergeAsync(target, absorbed);
        });

        Of(entries, "helper").Should().Contain(helper.ToString());
        Of(entries, "device").Should().Contain(absorbed.ToString());
        (await world.ScalarAsync($"SELECT \"AttachedToLogicalDeviceId\" FROM automation.helpers WHERE \"Id\" = '{helper}'")).Should().Be(target);
    }

    [Fact]
    public async Task Purging_a_retired_device_appends_its_attached_helper_beside_the_device()
    {
        var (device, helper, _) = await SeedRetiredDeviceWithHelperAsync();

        var entries = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<RetiredDevicePurger>()
            .PurgeAsync(TimeSpan.FromDays(30), DateTimeOffset.UtcNow, CancellationToken.None));

        AssertRemoved(entries, device, helper);
    }

    [Fact]
    public async Task A_plugin_removing_the_last_source_appends_the_attached_helper_beside_the_device()
    {
        var (device, helper, source) = await SeedDeviceWithHelperAsync();
        var sp = world.Services;
        await using var sink = new InfrastructureDeviceEventSink(
            world.PluginInstanceId,
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            sp.GetRequiredService<ISystemClock>(),
            NullLogger<InfrastructureDeviceEventSink>.Instance,
            pluginTypeId: null,
            ownershipIndex: new PluginDeviceOwnershipIndex());

        var entries = await world.CapturedByServicesAsync(_ => sink.DeviceRemovedAsync(source, CancellationToken.None));

        AssertRemoved(entries, device, helper);
    }

    [Fact]
    public async Task Removing_a_plugin_instance_appends_the_helper_of_each_device_it_deletes()
    {
        var owner = Guid.NewGuid();
        var device = Guid.NewGuid();
        var helper = Guid.NewGuid();
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstances.Add(new PluginInstance(owner, "removal-plugin", "Removal", true, Moment));
            await db.SaveChangesAsync();
            db.LogicalDevices.Add(new LogicalDevice(device, "Light", "Owned", null,
                new DeviceSource(owner, $"owned-{device:N}", "Light", null, Moment), Moment));
            db.Helpers.Add(new Helper(helper, HelperType.Boolean, $"owned_{device:N}", "Owned", "false", "{}", device, world.UserId, Moment));
            await db.SaveChangesAsync();
        }

        var entries = await world.CapturedByServicesAsync(sp => sp.GetRequiredService<IPluginManagementService>()
            .DeleteInstanceAsync(world.UserId, owner, CancellationToken.None));

        AssertRemoved(entries, device, helper);
    }

    [Fact]
    public async Task An_instance_removal_whose_append_rolls_the_transaction_back_surfaces_the_append_failure()
    {
        var owner = Guid.NewGuid();
        var device = Guid.NewGuid();
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstances.Add(new PluginInstance(owner, "rollback-plugin", "Rollback", true, Moment));
            await db.SaveChangesAsync();
            db.LogicalDevices.Add(new LogicalDevice(device, "Light", "Kept", null,
                new DeviceSource(world.PluginInstanceId, $"kept-{device:N}", "Light", null, Moment), Moment));
            await db.SaveChangesAsync();
            await seed.ServiceProvider.GetRequiredService<IDeviceExposureMetadataStore>()
                .ReplacePluginKeysAsync(device, owner, """{"cloud":1}""", Moment, CancellationToken.None);
        }

        var surfaced = await world.AppendFailsAsync(sp => sp.GetRequiredService<IPluginManagementService>()
            .DeleteInstanceAsync(world.UserId, owner, CancellationToken.None), rollsBack: true,
            onlyWhen: entries => entries.Any(entry => entry.AggregateType != "plugin_instance"));

        surfaced.Should().BeTrue("the caller sees the append failure, not a second rollback's complaint");
        await using var check = world.Scope();
        var verify = check.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var remaining = await verify.PluginInstances.AsNoTracking().SingleAsync(instance => instance.Id == owner);
        remaining.DeletingSinceUtc.Should().NotBeNull("the failed removal leaves the instance deleting, to be retried");
        remaining.IsEnabled.Should().BeFalse();
        (await verify.DeviceCloudExposures.CountAsync(row => row.LogicalDeviceId == device)).Should().Be(1);
    }

    private void AssertRemoved(IReadOnlyList<(string Type, string? Key)> entries, Guid device, Guid helper)
    {
        AssertHelperLogged(entries, helper);
        Of(entries, "device").Should().Contain(device.ToString());
        HelperRowsAsync(helper).GetAwaiter().GetResult().Should().Be(0, "the helper went with the device");
    }

    private static void AssertHelperLogged(IReadOnlyList<(string Type, string? Key)> entries, Guid helper) =>
        Of(entries, "helper").Should().BeEquivalentTo([helper.ToString(), null],
            "reeve-cluster 3.3.0 logs the database cascade from the device to its helpers as a keyless entry");

    private async Task<long> HelperRowsAsync(Guid helper) =>
        (long)(await world.ScalarAsync($"SELECT count(*) FROM automation.helpers WHERE \"Id\" = '{helper}'"))!;

    private static IReadOnlyList<string?> Of(IReadOnlyList<(string Type, string? Key)> entries, string type) =>
        entries.Where(entry => entry.Type == type).Select(entry => entry.Key).ToList();

    private void Permit(IServiceProvider sp)
    {
        var accessor = sp.GetRequiredService<ICurrentUserAccessor>();
        accessor.UserId.Returns(world.UserId);
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        var authorization = sp.GetRequiredService<Reeve.Application.Authorization.IAuthorizationService>().SeeingEveryDevice();
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>([PermissionCodes.DevicesManage]));
    }

    private async Task<(Guid Device, Guid Helper, string Source)> SeedDeviceWithHelperAsync()
    {
        var device = Guid.NewGuid();
        var helper = Guid.NewGuid();
        var external = $"removal-{device:N}";
        await using var seed = world.Scope();
        var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.LogicalDevices.Add(new LogicalDevice(device, "Light", "Removed lamp", null,
            new DeviceSource(world.PluginInstanceId, external, "Light", null, Moment), Moment));
        db.Helpers.Add(new Helper(helper, HelperType.Boolean, $"flag_{device:N}", "Flag", "false", "{}", device, world.UserId, Moment));
        await db.SaveChangesAsync();
        return (device, helper, external);
    }

    private async Task<(Guid Device, Guid Helper, string Source)> SeedRetiredDeviceWithHelperAsync()
    {
        var helper = Guid.NewGuid();
        var retiredAt = DateTimeOffset.UtcNow.AddDays(-40);
        await using var seed = world.Scope();
        var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var source = new DeviceSource(world.PluginInstanceId, $"retired-{Guid.NewGuid():N}", "Light", null, retiredAt.AddDays(-1));
        var original = new LogicalDevice(Guid.NewGuid(), "Light", "Old light", null, source, retiredAt.AddDays(-1));
        var result = LogicalDevice.RehomeSource(original, source.Id, "Switch", null, Guid.NewGuid(), retiredAt);
        db.LogicalDevices.AddRange(result.From, result.Target);
        db.Helpers.Add(new Helper(helper, HelperType.Boolean, $"left_{result.From.Id:N}", "Left", "false", "{}", result.From.Id, world.UserId, retiredAt));
        await db.SaveChangesAsync();
        return (result.From.Id, helper, source.ExternalId);
    }
}
