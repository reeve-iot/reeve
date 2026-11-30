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

        var loadResult = new PluginLoadResult(
            PluginBootFactories.None,
            new DiscoveryMatcherIndex([]),
            [],
            [
                new PluginAlertSubscriberType(typeof(FacadeSubscriber), "good.plugin", PluginManifestPermissions.Empty),
                new PluginAlertSubscriberType(typeof(PrivilegedSubscriber), "evil.plugin", PluginManifestPermissions.Empty),
            ],
            [],
            new HashSet<string>());

        var bus = new SystemAlertBus([], NullLogger<SystemAlertBus>.Instance, loadResult, provider);

        await bus.PublishAsync(MakeAlert());

        FacadeSubscriber.Calls.Should().Be(1, "the facade-only subscriber activates and runs");
        FacadeSubscriber.ReceivedHost.Should().BeSameAs(sentinelFacade, "it receives the grant-scoped facade");
        PrivilegedSubscriber.Calls.Should().Be(0, "a subscriber that ctor-injects ReeveDbContext must be refused (skipped), not run");
    }

    [Fact]
    public async Task PublishAsync_retries_facade_build_failure_on_later_publish()
    {
        RetrySubscriber.Reset();
        var factory = Substitute.For<IPluginHostServicesFactory>();
        var attempts = 0;
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (++attempts == 1)
                    return Task.FromException<IPluginHostServices>(new InvalidOperationException("temporary database failure"));
                recovered.TrySetResult();
                return Task.FromResult<IPluginHostServices>(CreateFacade(_.Arg<PluginHostServicesContext>()));
            });
        var time = new FakeTimeProvider();
        var bus = CreatePluginBus(factory, time, (typeof(RetrySubscriber), "test.plugin"));

        await bus.PublishAsync(MakeAlert());
        await bus.PublishAsync(MakeAlert());
        attempts.Should().Be(1, "the first retry is delayed to avoid repeated database work");
        time.Advance(TimeSpan.FromSeconds(5));
        await bus.PublishAsync(MakeAlert());
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await RetrySubscriber.Activated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => bus.SubscriberGrants().Count == 1);
        await bus.PublishAsync(MakeAlert());

        attempts.Should().Be(2);
        RetrySubscriber.Calls.Should().Be(1);
        bus.SubscriberGrants().Should().ContainSingle();
    }

    [Fact]
    public async Task PublishAsync_delivers_healthy_subscribers_while_retry_build_is_blocked()
    {
        HealthySubscriber.Calls = 0;
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource<IPluginHostServices>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedOwnerAttempts = 0;
        var time = new FakeTimeProvider();
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var context = call.Arg<PluginHostServicesContext>();
                if (context.PluginTypeId == "flaky.plugin" && ++failedOwnerAttempts == 1)
                    return Task.FromException<IPluginHostServices>(new InvalidOperationException("temporary failure"));
                if (context.PluginTypeId == "flaky.plugin")
                {
                    retryStarted.TrySetResult();
                    return releaseRetry.Task;
                }
                return Task.FromResult(Substitute.For<IPluginHostServices>());
            });
        var bus = CreatePluginBus(factory, time,
            (typeof(RetrySubscriber), "flaky.plugin"), (typeof(HealthySubscriber), "healthy.plugin"));

        try
        {
            await bus.PublishAsync(MakeAlert());
            time.Advance(TimeSpan.FromSeconds(5));
            await bus.PublishAsync(MakeAlert());
            await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            await bus.PublishAsync(MakeAlert()).WaitAsync(TimeSpan.FromSeconds(2));

            HealthySubscriber.Calls.Should().Be(3);
        }
        finally
        {
            releaseRetry.TrySetResult(Substitute.For<IPluginHostServices>());
        }
    }

    [Fact]
    public async Task PublishAsync_retries_a_repeated_failure_after_backoff()
    {
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource<IPluginHostServices>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++attempts == 1
                ? Task.FromException<IPluginHostServices>(new InvalidOperationException("temporary failure"))
                : StartBlockedRetry());
        Task<IPluginHostServices> StartBlockedRetry()
        {
            retryStarted.TrySetResult();
            return releaseRetry.Task;
        }

        var time = new FakeTimeProvider();
        var bus = CreatePluginBus(factory, time, (typeof(RetrySubscriber), "test.plugin"));
        try
        {
            await bus.PublishAsync(MakeAlert());
            await bus.PublishAsync(MakeAlert());
            attempts.Should().Be(1);
            time.Advance(TimeSpan.FromSeconds(5));
            await bus.PublishAsync(MakeAlert());
            await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            attempts.Should().Be(2);
        }
        finally
        {
            releaseRetry.TrySetResult(Substitute.For<IPluginHostServices>());
        }
    }

    [Fact]
    public async Task PublishAsync_does_not_retry_activation_refusal()
    {
        PrivilegedSubscriber.Reset();
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices>()));
        var bus = CreatePluginBus(factory, TimeProvider.System, (typeof(PrivilegedSubscriber), "test.plugin"));

        await bus.PublishAsync(MakeAlert());
        await bus.PublishAsync(MakeAlert());

        await factory.Received(1).CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>());
        PrivilegedSubscriber.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_grant_that_moves_during_the_first_build_is_built_again_and_the_triggering_alert_is_delivered()
    {
        RetrySubscriber.Reset();
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices>()));
        var guard = new RefusingArmGuard(refusals: 1);
        var bus = CreatePluginBus(factory, TimeProvider.System, guard, (typeof(RetrySubscriber), "test.plugin"));

        await bus.PublishAsync(MakeAlert());

        await factory.Received(2).CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>());
        RetrySubscriber.Calls.Should().Be(1);
    }

    private sealed class RefusingArmGuard(int refusals) : IPluginGenerationGuard
    {
        public Reeve.Cluster.IGeneration? BeginBuild() => null;

        public bool TryArm(string pluginTypeId, Reeve.Cluster.IGeneration? builtOn, Func<bool> publish) =>
            refusals-- > 0 ? false : publish();

        public bool TryRegister(Guid instanceId, Reeve.Cluster.IGeneration? builtOn, Func<bool> publish) => publish();

        public IPluginDispatchView OpenDispatch() => throw new NotSupportedException();
    }

    [Fact]
    public async Task PublishAsync_builds_successful_subscriber_once_across_publishes()
    {
        RetrySubscriber.Calls = 0;
        var factory = Substitute.For<IPluginHostServicesFactory>();
        factory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Substitute.For<IPluginHostServices>()));
        var bus = CreatePluginBus(factory, TimeProvider.System, (typeof(RetrySubscriber), "test.plugin"));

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
        var bus = CreatePluginBus(factory, TimeProvider.System, (typeof(BlockingSubscriber), "test.plugin"));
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
        var bus = CreatePluginBus(factory, TimeProvider.System, (typeof(LocatingSubscriber), "owner.type"));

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

    private static SystemAlertBus CreatePluginBus(
        IPluginHostServicesFactory factory,
        TimeProvider timeProvider,
        params (Type SubscriberType, string OwnerPluginTypeId)[] entries) =>
        CreatePluginBus(factory, timeProvider, null, entries);

    private static SystemAlertBus CreatePluginBus(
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
        var loadResult = new PluginLoadResult(
            PluginBootFactories.None, new DiscoveryMatcherIndex([]), [],
            entries.Select(entry => new PluginAlertSubscriberType(
                entry.SubscriberType, entry.OwnerPluginTypeId, PluginManifestPermissions.Empty)).ToArray(), [],
            new HashSet<string>());
        return new SystemAlertBus([], NullLogger<SystemAlertBus>.Instance, loadResult, provider, timeProvider);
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

    private sealed class HealthySubscriber(IPluginHostServices host) : ISystemAlertSubscriber
    {
        public static int Calls;
        public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct)
        {
            _ = host;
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
