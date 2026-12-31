using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class DeviceDefinitionAnnouncerTests : IDisposable
{
    private const string Channels = "outlet.channels";
    private const string Power = "outlet.isOn";
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly IDeviceRealtimeNotifier notifier = Substitute.For<IDeviceRealtimeNotifier>();
    private readonly List<DeviceDefinitionChangedEvent> sent = [];
    private readonly Warnings warnings = new();
    private readonly ServiceProvider provider;

    public DeviceDefinitionAnnouncerTests()
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database));
        services.AddSingleton(notifier);
        provider = services.BuildServiceProvider();
        notifier.When(target => target.NotifyDeviceDefinitionChangedAsync(
                Arg.Any<DeviceDefinitionChangedEvent>(), Arg.Any<CancellationToken>()))
            .Do(call => sent.Add(call.Arg<DeviceDefinitionChangedEvent>()));
    }

    public void Dispose() => provider.Dispose();

    [Fact]
    public async Task A_definition_names_every_source_by_priority_with_the_names_and_critical_flags_each_is_shown_with()
    {
        var instance = Guid.NewGuid();
        var main = new DeviceSource(instance, "strip-main", "Outlet", null, Now);
        var backup = new DeviceSource(instance, "strip-backup", "Outlet", null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Outlet", "Strip", null, main, Now);
        device.AttachSource(backup, Now);
        device.RenameSourceChannel(backup.Id, $"{Channels}[1].isOn", "Heater", Now);
        device.SetCriticalCapabilityKeys([Power]);
        await StoreAsync(db =>
        {
            db.LogicalDevices.Add(device);
            db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), device.Id, Channels, 1, "Kettle"));
            db.DeviceCurrentStates.AddRange(Declaring(main), Declaring(backup));
        });

        await Announcer().AnnounceAsync([device.Id]);

        var definition = sent.Should().ContainSingle().Subject;
        definition.DeviceId.Should().Be(device.Id);
        definition.DeviceType.Should().Be("Outlet");
        NameOfChannel(definition.AvailabilityDescriptor).Should().Be("Kettle");
        IsPowerCritical(definition.AvailabilityDescriptor).Should().BeTrue();
        definition.Sources.Select(source => source.DeviceSourceId).Should().Equal(main.Id, backup.Id);
        definition.Sources.Select(source => NameOfChannel(source.AvailabilityDescriptor)).Should().Equal("Socket 1", "Heater");
        definition.Sources.Should().AllSatisfy(source => IsPowerCritical(source.AvailabilityDescriptor).Should().BeFalse());
    }

    [Fact]
    public async Task A_removed_device_sends_nothing_and_a_device_that_declared_nothing_sends_an_empty_definition()
    {
        var source = new DeviceSource(Guid.NewGuid(), "bare", "Light", null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, Now);
        await StoreAsync(db => db.LogicalDevices.Add(device));

        await Announcer().AnnounceAsync([Guid.NewGuid(), device.Id]);

        var definition = sent.Should().ContainSingle().Subject;
        definition.DeviceId.Should().Be(device.Id);
        definition.AvailabilityDescriptor.Should().BeNull();
        definition.Sources.Should().ContainSingle().Which.AvailabilityDescriptor.Should().BeNull();
        warnings.Messages.Should().BeEmpty();
    }

    [Theory]
    [InlineData("notifier")]
    [InlineData("database")]
    public async Task A_definition_that_cannot_be_sent_is_reported_and_does_not_fail_the_caller(string failing)
    {
        var source = new DeviceSource(Guid.NewGuid(), "bare", "Light", null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, Now);
        await StoreAsync(db => db.LogicalDevices.Add(device));
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        if (failing == "database")
        {
            scopes = Substitute.For<IServiceScopeFactory>();
            scopes.CreateScope().Throws(new InvalidOperationException("the database is away"));
        }
        else
        {
            notifier.NotifyDeviceDefinitionChangedAsync(Arg.Any<DeviceDefinitionChangedEvent>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(new InvalidOperationException("the hub is gone"));
        }

        var announce = () => Announcer(scopes).AnnounceAsync([device.Id]);

        await announce.Should().NotThrowAsync();
        warnings.Messages.Should().ContainSingle().Which.Should().Contain("1 devices was not sent");
    }

    private DeviceDefinitionAnnouncer Announcer(IServiceScopeFactory? scopes = null) =>
        new(scopes ?? provider.GetRequiredService<IServiceScopeFactory>(), warnings);

    private async Task StoreAsync(Action<ReeveDbContext> add)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        add(db);
        await db.SaveChangesAsync();
    }

    private static DeviceCurrentState Declaring(DeviceSource source) =>
        new(source.Id, null, Now, Now, capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
            new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
            [
                new CapabilityAvailability(Channels, CapabilityKind.Channel, true, "Channels")
                {
                    Channels = [new ChannelDeclaration(1, "first", "Socket 1")],
                },
                new CapabilityAvailability(Power, CapabilityKind.Toggle, true, "Power"),
            ]),
            CapabilityDescriptorSerialization.Options));

    private static string NameOfChannel(CapabilityAvailabilityDescriptor? descriptor) =>
        descriptor!.Capabilities.Single(capability => capability.Key == Channels).Channels!.Single().Label;

    private static bool IsPowerCritical(CapabilityAvailabilityDescriptor? descriptor) =>
        descriptor!.Capabilities.Single(capability => capability.Key == Power).IsCritical;

    private sealed class Warnings : ILogger<DeviceDefinitionAnnouncer>
    {
        private readonly ConcurrentQueue<string> messages = new();

        public IReadOnlyCollection<string> Messages => messages;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                messages.Enqueue(formatter(state, exception));
            }
        }
    }
}
