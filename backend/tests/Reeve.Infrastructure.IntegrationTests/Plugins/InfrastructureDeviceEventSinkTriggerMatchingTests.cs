using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAuthoring.Building;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkTriggerMatchingTests
{
    private const string Source = "switch-1";
    private static readonly DateTimeOffset At = new(2026, 11, 7, 10, 0, 0, TimeSpan.Zero);

    private readonly List<AutomationFire> _fires = [];
    private readonly FailingCommit _commits = new();

    public InfrastructureDeviceEventSinkTriggerMatchingTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_switched_channel_fires_once_even_when_the_first_commit_of_its_report_fails(bool firstCommitFails)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        await using var provider = CreateProvider(db, clock);
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, Source, "Wall switch", "Switch", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        await db.SaveChangesAsync();

        var states = new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        var events = new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance);
        await SubscriberFor(deviceId, states, events, clock).StartAsync(CancellationToken.None);
        await using var sink = new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            states,
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            events,
            clock,
            NullLogger<InfrastructureDeviceEventSink>.Instance);
        await sink.DeviceCapabilitiesChangedAsync(
            Source,
            CanonicalAvailability.For(CanonicalContracts.DeviceType.Switch).Channels("switch.channels", controllable: true, [new CanonicalContracts.ChannelDeclaration(0, null, "Main")]).Build(),
            CancellationToken.None);
        await sink.DeviceStateChangedAsync(Source, Switch(isOn: false, clock.UtcNow), "{}", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        _fires.Should().BeEmpty();

        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passesLeft = firstCommitFails ? 2 : 1;
        sink.ProcessedStateUpdateObserver = (_, _, _) =>
        {
            if (--passesLeft == 0) stored.TrySetResult();
        };
        _commits.FailNext = firstCommitFails;
        clock.UtcNow = At.AddSeconds(5);
        await sink.DeviceStateChangedAsync(Source, Switch(isOn: true, clock.UtcNow), "{}", CancellationToken.None);
        await stored.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await sink.WaitForSinkFlushAsync();

        _commits.Failed.Should().Be(firstCommitFails);
        var fire = _fires.Should().ContainSingle().Subject;
        fire.FiringDeviceId.Should().Be(deviceId);
        fire.OccurredAtUtc.Should().Be(clock.UtcNow);
    }

    private TriggerFeedSubscriber SubscriberFor(
        Guid deviceId, InfrastructureDeviceStateFeed states, InfrastructureDeviceEventFeed events, TestClock clock)
    {
        var automation = new AutomationRow(Guid.NewGuid(), true, Guid.NewGuid(), null, false, Guid.NewGuid());
        var trigger = new TriggerRow(
            Guid.NewGuid(), automation.Id, BuiltInTriggerTypes.StateChange,
            $$"""{"deviceId":"{{deviceId}}","canonicalCapabilityKey":"switch.channels[0].isOn","toValue":"true"}""", true);
        var automations = Substitute.For<IConfigView<AutomationState>>();
        automations.TryGet().Returns(AutomationState.Build([automation], [trigger]));
        var fires = Substitute.For<IAutomationFires>();
        fires.When(service => service.Enqueue(Arg.Any<AutomationFire>())).Do(call => _fires.Add(call.Arg<AutomationFire>()));
        return new TriggerFeedSubscriber(
            states, events, new AutomationTriggerIndexes(automations, NullLogger<AutomationTriggerIndex>.Instance), fires, clock,
            Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()),
            NullLogger<TriggerFeedSubscriber>.Instance);
    }

    private static CanonicalContracts.SwitchDevice Switch(bool isOn, DateTimeOffset observedAt) =>
        new(Guid.NewGuid(), Source, "Wall switch", Online: true, observedAt, Channels: [new CanonicalContracts.SwitchChannel(0, IsOn: isOn)]);

    private ServiceProvider CreateProvider(ReeveDbContext db, TestClock clock)
    {
        var connectionString = db.Database.GetConnectionString();
        var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseNpgsql(connectionString).WithIngestViewCaching(sp).AddInterceptors(_commits).WithApplicationServices().Options));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        TelemetryRedisTestSupport.RegisterStore(services, clock);
        return services.BuildServiceProvider();
    }

    private sealed class FailingCommit : DbTransactionInterceptor
    {
        private volatile bool _failNext;

        public bool FailNext { set => _failNext = value; }

        public bool Failed { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!_failNext) return ValueTask.FromResult(result);
            _failNext = false;
            Failed = true;
            throw new TimeoutException("The commit timed out.");
        }
    }
}
