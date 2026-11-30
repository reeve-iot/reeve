using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DeviceEventEdgePublisherTests
{
    private const string NeverOpened = "Host=localhost;Port=1;Database=never-opened;Username=none;Password=none";

    [Fact]
    public async Task A_failed_realtime_push_still_records_the_event_in_the_history_log()
    {
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        notifier.NotifyDeviceEventOccurredAsync(Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException());
        var writes = new EventLogWrites();
        var options = new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(NeverOpened).AddInterceptors(writes).Options;
        await using var services = new ServiceCollection()
            .AddSingleton(notifier)
            .AddScoped(_ => new ReeveDbContext(options))
            .BuildServiceProvider();
        var publisher = new DeviceEventEdgePublisher(
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance, "test");
        var deviceId = Guid.NewGuid();

        var publish = () => publisher.PublishAsync(deviceId,
            new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.ButtonDoubleClick, new DeviceEventPayload(ButtonIndex: 1), DateTimeOffset.UtcNow),
            rawPayload: null, observedAtUtc: null, CancellationToken.None);

        await publish.Should().ThrowAsync<TimeoutException>();
        writes.Saved.Should().ContainSingle().Which.LogicalDeviceId.Should().Be(deviceId);
    }

    private sealed class EventLogWrites : SaveChangesInterceptor
    {
        public List<DeviceEventLog> Saved { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var added = eventData.Context!.ChangeTracker.Entries<DeviceEventLog>()
                .Where(entry => entry.State == EntityState.Added)
                .Select(entry => entry.Entity)
                .ToList();
            Saved.AddRange(added);
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(added.Count));
        }
    }
}
