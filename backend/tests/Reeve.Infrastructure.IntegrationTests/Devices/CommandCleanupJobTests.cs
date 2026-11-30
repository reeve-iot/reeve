using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class CommandCleanupJobTests
{
    [Fact]
    public async Task Cleanup_times_out_only_old_pending_commands_and_deletes_only_rows_past_retention()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var deviceId = Guid.NewGuid();
        db.LogicalDevices.Add(new LogicalDevice(deviceId, "Light", "Cleanup test", null,
            new DeviceSource(Guid.NewGuid(), "cleanup-test", "Light", "1.0.0", now), now));

        var oldPending = Command(deviceId, CommandExecutionStatus.Pending, now.AddMinutes(-6));
        var recentPending = Command(deviceId, CommandExecutionStatus.Pending, now.AddMinutes(-4));
        var oldCompleted = Command(deviceId, CommandExecutionStatus.Failed, now.AddMinutes(-6));
        var expired = Command(deviceId, CommandExecutionStatus.Succeeded, now.AddDays(-91));
        var retained = Command(deviceId, CommandExecutionStatus.Succeeded, now.AddDays(-89));
        db.DeviceCommandLogs.AddRange(oldPending, recentPending, oldCompleted, expired, retained);
        await db.SaveChangesAsync();

        var provider = new ServiceProviderForContext(db);
        var scopeFactory = new ScopeFactoryForContext(provider);
        var service = new CommandCleanupJob(
            scopeFactory, TimeProvider.System, NullLogger<CommandCleanupJob>.Instance);

        await service.RunCleanupAsync(CancellationToken.None);

        var remaining = await db.DeviceCommandLogs.AsNoTracking().ToDictionaryAsync(log => log.Id);
        remaining.Should().HaveCount(4);
        remaining[oldPending.Id].Status.Should().Be(CommandExecutionStatus.TimedOut);
        remaining[oldPending.Id].CompletedAtUtc.Should().NotBeNull();
        remaining[recentPending.Id].Status.Should().Be(CommandExecutionStatus.Pending);
        remaining[oldCompleted.Id].Status.Should().Be(CommandExecutionStatus.Failed);
        remaining.Should().ContainKey(retained.Id);
        remaining.Should().NotContainKey(expired.Id);
    }

    private static DeviceCommandLog Command(Guid deviceId, CommandExecutionStatus status, DateTimeOffset createdAt) =>
        new(Guid.NewGuid(), deviceId, null, "turnOn", null, status, createdAt);

    private sealed class ServiceProviderForContext(ReeveDbContext db) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(ReeveDbContext) ? db : null;
    }

    private sealed class ScopeFactoryForContext(IServiceProvider provider) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(provider);
    }

    private sealed class Scope(IServiceProvider provider) : IServiceScope
    {
        public IServiceProvider ServiceProvider => provider;
        public void Dispose() { }
    }
}
