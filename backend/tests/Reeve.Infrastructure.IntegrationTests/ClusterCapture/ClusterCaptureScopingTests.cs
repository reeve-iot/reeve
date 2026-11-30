using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.ClusterCapture;

[Collection("InfrastructureIntegration")]
public sealed class ClusterCaptureScopingTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly DateTimeOffset Later = new(2026, 2, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_renamed_device_is_captured_once_in_the_transaction_that_commits_the_rename()
    {
        var device = Guid.NewGuid();
        await using (var seed = world.Scope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var source = new DeviceSource(world.PluginInstanceId, $"rename-{device:N}", "Light", null, Later);
            db.LogicalDevices.Add(new LogicalDevice(device, "Light", "Before", null, source, Later));
            await db.SaveChangesAsync();
        }

        var entries = await world.CapturedAsync(async db =>
        {
            var logical = await db.LogicalDevices.SingleAsync(d => d.Id == device);
            logical.Rename("After", Later.AddDays(1));
            await db.SaveChangesAsync();
        });

        entries.Should().Equal(
            [("device", device.ToString())],
            "the rename opens its own transaction before the capture sees the save, and the entry must be in the one that commits");
        await using var read = world.Scope();
        (await read.ServiceProvider.GetRequiredService<ReeveDbContext>().LogicalDevices.AsNoTracking()
            .SingleAsync(d => d.Id == device)).FriendlyName.Should().Be("After");
    }
}
