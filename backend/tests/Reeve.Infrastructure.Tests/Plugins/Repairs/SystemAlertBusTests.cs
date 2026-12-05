using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Tests.Plugins.Repairs;

public sealed class SystemAlertBusTests
{
    private static RepairsIssueRaisedEvent MakeAlert(string code = "test-code", string severity = "Error") =>
        new(
            IssueId: Guid.NewGuid(),
            PluginInstanceId: Guid.NewGuid(),
            Code: code,
            Severity: severity,
            Message: "Something went wrong.",
            FixHint: null,
            RepairFlowId: null,
            RaisedAtUtc: DateTimeOffset.UtcNow);

    [Fact]
    public async Task PublishAsync_subscriber_failure_does_not_propagate()
    {
        var faultySubscriber = Substitute.For<ISystemAlertSubscriber>();
        faultySubscriber
            .OnAlertRaisedAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("boom"));

        var bus = new SystemAlertBus([faultySubscriber], NullLogger<SystemAlertBus>.Instance);
        var alert = MakeAlert();

        await bus.Invoking(b => b.PublishAsync(alert)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task PublishAsync_all_subscribers_called_even_when_earlier_one_throws()
    {
        var faultySubscriber = Substitute.For<ISystemAlertSubscriber>();
        faultySubscriber
            .OnAlertRaisedAsync(Arg.Any<RepairsIssueRaisedEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new Exception("first subscriber boom"));

        var goodSubscriber = Substitute.For<ISystemAlertSubscriber>();

        var bus = new SystemAlertBus([faultySubscriber, goodSubscriber], NullLogger<SystemAlertBus>.Instance);
        var alert = MakeAlert();

        await bus.PublishAsync(alert);

        await goodSubscriber.Received(1).OnAlertRaisedAsync(alert, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PublishAsync_with_no_subscribers_completes_without_error()
    {
        var bus = new SystemAlertBus([], NullLogger<SystemAlertBus>.Instance);
        await bus.Invoking(b => b.PublishAsync(MakeAlert())).Should().NotThrowAsync();
    }

    [Fact]
    public async Task PublishAsync_calls_all_healthy_subscribers()
    {
        var sub1 = Substitute.For<ISystemAlertSubscriber>();
        var sub2 = Substitute.For<ISystemAlertSubscriber>();
        var bus = new SystemAlertBus([sub1, sub2], NullLogger<SystemAlertBus>.Instance);
        var alert = MakeAlert();

        await bus.PublishAsync(alert);

        await sub1.Received(1).OnAlertRaisedAsync(alert, Arg.Any<CancellationToken>());
        await sub2.Received(1).OnAlertRaisedAsync(alert, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PublishAsync_activates_plugin_subscriber_with_facade_but_denies_privileged_ctor_deps()
    {
        FacadeSubscriber.Reset();
        PrivilegedSubscriber.Reset();

        var sentinelFacade = Substitute.For<IPluginHostServices>();
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(sentinelFacade));
        var sysResolver = Substitute.For<IPluginSystemUserResolver>();
        sysResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        sc.AddSingleton(hostFactory);
        sc.AddSingleton(sysResolver);
        using var provider = sc.BuildServiceProvider();

        var bus = new SystemAlertBus([], NullLogger<SystemAlertBus>.Instance, provider, null, new InProcessAlertSubscribers(provider));
        var good = await bus.ReplaceOwnedAsync(
            "good.plugin", [InProcessAlertSubscribers.Entry(typeof(FacadeSubscriber), "good.plugin")], RegistryCommits.Immediate, CancellationToken.None);
        var evil = await bus.ReplaceOwnedAsync(
            "evil.plugin", [InProcessAlertSubscribers.Entry(typeof(PrivilegedSubscriber), "evil.plugin")], RegistryCommits.Immediate, CancellationToken.None);

        await bus.PublishAsync(MakeAlert());

        good.Result.Should().Be(AlertSubscriberReplacementResult.Replaced);
        evil.Result.Should().Be(AlertSubscriberReplacementResult.Failed);

        FacadeSubscriber.Calls.Should().Be(1, "the facade-only subscriber activates and runs");
        FacadeSubscriber.ReceivedHost.Should().BeSameAs(sentinelFacade, "it receives the grant-scoped facade");
        PrivilegedSubscriber.Calls.Should().Be(0, "a subscriber that ctor-injects ReeveDbContext must be refused (skipped), not run");
    }

    [Fact]
    public async Task PublishAsync_builds_successful_subscriber_once_across_publishes()
    {
        RetrySubscriber.Calls = 0;
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices>()));
        var bus = await CreatePluginBusAsync(factory, TimeProvider.System, (typeof(RetrySubscriber), "test.plugin"));

        await bus.PublishAsync(MakeAlert());
        await bus.PublishAsync(MakeAlert());
        await bus.PublishAsync(MakeAlert());

        await factory.Received(1).CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>());
        RetrySubscriber.Calls.Should().Be(3);
    }

    [Fact]
    public async Task Rebuild_keeps_the_previous_facade_alive_until_its_inflight_delivery_finishes()
    {
        BlockingSubscriber.Reset();
        var resources = new List<TrackedResource>();
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var resource = new TrackedResource();
                resources.Add(resource);
                var facade = CreateTrackedFacade(call.Arg<PluginHostServicesContext>(), resource);
                return Task.FromResult<IPluginHostServices>(facade);
            });
        var bus = await CreatePluginBusAsync(factory, TimeProvider.System, (typeof(BlockingSubscriber), "test.plugin"));
        await bus.PublishAsync(MakeAlert());
        var grant = bus.SubscriberGrants().Single();

        var delivery = bus.PublishAsync(MakeAlert());
        await BlockingSubscriber.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var rebuild = bus.RebuildForGrantAsync(grant, CancellationToken.None);
        await WaitUntilAsync(() => resources.Count == 2);
        await Task.Yield();
        resources[0].IsDisposed.Should().BeFalse("the old facade must remain alive while its handler is running");

        BlockingSubscriber.Release.TrySetResult();
        await delivery;
        (await rebuild).Should().Be(AlertSubscriberRebuild.Rebuilt);
        await resources[0].Disposed.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_plugin_alert_subscriber_locates_only_the_output_instances_of_its_owners_type()
    {
        var own = (Guid.NewGuid(), Substitute.For<IOutputPlugin>());
        var foreign = (Guid.NewGuid(), Substitute.For<IOutputPlugin>());
        var running = Substitute.For<IOutputPluginsByType>();
        running.GetOutputPluginsOf(Arg.Any<string>()).Returns(call =>
            string.Equals(call.Arg<string>(), "owner.type", StringComparison.OrdinalIgnoreCase) ? [own] : [foreign]);
        var wiring = DefaultSubFacadeWiringOutputLocatorTests.Build(running);
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var context = call.Arg<PluginHostServicesContext>();
                var bag = wiring.Wire([], PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll, context);
                return Task.FromResult<IPluginHostServices>(CreateFacade(context, bag));
            });
        LocatingSubscriber.Located = null;
        var bus = await CreatePluginBusAsync(factory, TimeProvider.System, (typeof(LocatingSubscriber), "owner.type"));

        await bus.PublishAsync(MakeAlert());

        LocatingSubscriber.Located.Should().Equal(own.Item1);
    }

    private sealed class LocatingSubscriber(IPluginHostServices host) : ISystemAlertSubscriber
    {
        public static IReadOnlyList<Guid>? Located;

        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            Located = host.TryGet<IOutputPluginLocator>()!.GetOutputPlugins().Select(p => p.InstanceId).ToList();
            return Task.CompletedTask;
        }
    }

    private static Task<SystemAlertBus> CreatePluginBusAsync(
        IPluginHostServicesFactory factory,
        TimeProvider timeProvider,
        params (Type SubscriberType, string OwnerPluginTypeId)[] entries) =>
        CreatePluginBusAsync(factory, timeProvider, null, entries);

    private static async Task<SystemAlertBus> CreatePluginBusAsync(
        IPluginHostServicesFactory factory,
        TimeProvider timeProvider,
        IPluginGenerationGuard? guard,
        params (Type SubscriberType, string OwnerPluginTypeId)[] entries)
    {
        var sysResolver = Substitute.For<IPluginSystemUserResolver>();
        sysResolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddSingleton(factory);
        services.AddSingleton(sysResolver);
        if (guard is not null)
            services.AddSingleton(guard);
        var provider = services.BuildServiceProvider();
        var bus = new SystemAlertBus([], NullLogger<SystemAlertBus>.Instance, provider, timeProvider, new InProcessAlertSubscribers(provider));
        foreach (var owner in entries.GroupBy(entry => entry.OwnerPluginTypeId))
        {
            await bus.ReplaceOwnedAsync(
                owner.Key, [.. owner.Select(entry => InProcessAlertSubscribers.Entry(entry.SubscriberType, entry.OwnerPluginTypeId))],
                RegistryCommits.Immediate, CancellationToken.None);
        }

        return bus;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        await Spin.UntilAsync(condition, TimeSpan.FromSeconds(2));
    }

    private static PluginHostServices CreateFacade(PluginHostServicesContext context) =>
        CreateFacade(context, new Dictionary<Type, object>());

    private static PluginHostServices CreateFacade(PluginHostServicesContext context, IReadOnlyDictionary<Type, object> bag)
    {
        return new PluginHostServices(
            Substitute.For<IPluginAuditSink>(), Substitute.For<IDeviceEventSink>(),
            new MemoryCache(new MemoryCacheOptions()), NullLogger.Instance,
            Substitute.For<IPluginIssueRegistry>(), Substitute.For<IPluginDataProtector>(), "test-replica",
            context.Requested.Codes, PluginDeviceTypeScope.AllTypes, bag, Array.Empty<object>())
        {
            GrantSnapshot = new PluginGrantSnapshot(context.PluginTypeId, context.RepositoryId, context.Requested,
                PluginEffectiveGrant.AtRequested(context.Requested)),
        };
    }

    private static PluginHostServices CreateTrackedFacade(PluginHostServicesContext context, TrackedResource resource)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new PluginHostServices(Substitute.For<IPluginAuditSink>(), Substitute.For<IDeviceEventSink>(), cache,
            NullLogger.Instance, Substitute.For<IPluginIssueRegistry>(), Substitute.For<IPluginDataProtector>(),
            "test-replica", context.Requested.Codes, PluginDeviceTypeScope.AllTypes,
            new Dictionary<Type, object>(), [cache, resource])
        {
            GrantSnapshot = new PluginGrantSnapshot(context.PluginTypeId, context.RepositoryId, context.Requested,
                PluginEffectiveGrant.AtRequested(context.Requested)),
        };
    }

    private sealed class TrackedResource : IAsyncDisposable
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsDisposed => _disposed.Task.IsCompleted;
        public Task Disposed => _disposed.Task;
        public ValueTask DisposeAsync() { _disposed.TrySetResult(); return ValueTask.CompletedTask; }
    }

    private sealed class BlockingSubscriber : ISystemAlertSubscriber
    {
        private static int calls;
        public static TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public static TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public BlockingSubscriber(IPluginHostServices host) => _ = host;
        public static void Reset()
        {
            calls = 0;
            Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        public async Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            if (Interlocked.Increment(ref calls) == 1) return;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
    }

    private sealed class RetrySubscriber : ISystemAlertSubscriber
    {
        public static int Calls;
        public static TaskCompletionSource Activated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly IPluginHostServices _host;

        public RetrySubscriber(IPluginHostServices host)
        {
            _host = host;
            Activated.TrySetResult();
        }

        public static void Reset() { Calls = 0; Activated = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            _ = _host;
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class FacadeSubscriber(IPluginHostServices host) : ISystemAlertSubscriber
    {
        public static int Calls;
        public static IPluginHostServices? ReceivedHost;
        public static void Reset() { Calls = 0; ReceivedHost = null; }

        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            Calls++;
            ReceivedHost = host;
            return Task.CompletedTask;
        }
    }

    private sealed class PrivilegedSubscriber(ReeveDbContext db) : ISystemAlertSubscriber
    {
        public static int Calls;
        public static void Reset() => Calls = 0;
        private readonly ReeveDbContext _db = db;

        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            _ = _db;
            Calls++;
            return Task.CompletedTask;
        }
    }
}
