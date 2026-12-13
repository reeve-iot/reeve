using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmTriggerProxyTests
{
    private static WasmPluginDescriptor TriggerDescriptor() =>
        WasmDescriptorJson.Parse("{\"schemaVersion\":\"1.0.0\",\"kind\":\"trigger\",\"displayName\":\"T\"}");

    private static IServiceScopeFactory BuildScopeFactory(
        IPluginHostServices host, bool registerDatabase = true, Action<PluginHostServicesContext>? onContext = null)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        if (registerDatabase)
        {
            sc.AddDbContext<ReeveDbContext>(o => o
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        }

        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onContext?.Invoke(call.Arg<PluginHostServicesContext>());
                return Task.FromResult(host);
            });
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));

        sc.AddSingleton(hostFactory);
        sc.AddSingleton(resolver);
        return sc.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static (IServiceScopeFactory Scopes, StubGrantStore Store, Func<IPluginHostServices?> Built) BuildRealHostScopeFactory(bool registerDatabase = true)
    {
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));

        var provider = sc.BuildServiceProvider();
        var store = new StubGrantStore();
        var wiring = Substitute.For<ISubFacadeWiring>();
        wiring.Wire(
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<PluginDeviceTypeScope>(),
                Arg.Any<PluginEgressScope>(),
                Arg.Any<PluginHostServicesContext>())
            .Returns(new Dictionary<Type, object>());

        var real = new PluginHostServicesFactory(
            grantStore: store,
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            cacheFactory: () => new MemoryCache(new MemoryCacheOptions()),
            subFacadeWiring: wiring,
            replicaIdentity: new ReplicaIdentity(envReplicaId: "replica-A", configuredReplicaId: null),
            knownSecretRegistry: new Reeve.Infrastructure.Observability.KnownSecretRegistry());

        IPluginHostServices? built = null;
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(async call =>
            {
                built = await real.CreateAsync(
                    call.ArgAt<PluginHostServicesContext>(0), call.ArgAt<CancellationToken>(1));
                return built;
            });

        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        var outer = new ServiceCollection();
        outer.AddLogging();
        if (registerDatabase)
        {
            outer.AddDbContext<ReeveDbContext>(o => o
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        }

        outer.AddSingleton(hostFactory);
        outer.AddSingleton(resolver);
        return (outer.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), store, () => built);
    }

    private sealed class StubGrantStore : IPluginGrantStore
    {
        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct)
            => Task.FromResult<
                (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
                 IReadOnlyCollection<string> Hosts)?>(
                    ([PluginPermissions.DevicesRead], Array.Empty<string>(), Array.Empty<string>()));
    }

    private static WasmTriggerProxy NewProxy(IWasmRuntime runtime, IWasmModule module, ITypedDeviceStateFeed grantedFeed)
    {
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        return new WasmTriggerProxy(
            runtime, "/x/plugin.wasm", TriggerDescriptor(), new Dictionary<string, string>(),
            "acme.trigger", PluginManifestPermissions.Empty, BuildScopeFactory(HostWithDeviceRead(grantedFeed)),
            NullLogger.Instance);
    }

    private static TypedDeviceSnapshot Snapshot(string sourceId = "lamp-1")
        => new(Guid.NewGuid(), sourceId, "light", true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task StartAsync_loads_the_module_with_the_grant_scoped_host_not_deny_all()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        var grantScopedHost = Substitute.For<IPluginHostServices>();
        WasmModuleOptions? captured = null;
        runtime.LoadModule(Arg.Any<string>(), Arg.Do<WasmModuleOptions>(o => captured = o)).Returns(module);

        await using var proxy = new WasmTriggerProxy(
            runtime, "/x/plugin.wasm", TriggerDescriptor(), new Dictionary<string, string>(),
            "acme.trigger", PluginManifestPermissions.Empty, BuildScopeFactory(grantScopedHost), NullLogger.Instance);
        await proxy.StartAsync(new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask), CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.HostServices.Should().BeSameAs(grantScopedHost,
            "a WASM trigger must run under the grant-scoped facade (so granted host imports work), not DenyAllHostServices");
    }

    [Fact]
    public async Task The_host_services_of_a_trigger_say_its_id_is_no_plugin_instance()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        PluginHostServicesContext? captured = null;
        var triggerId = Guid.NewGuid();
        var config = new Dictionary<string, string> { [Reeve.Infrastructure.Automations.TriggerSyncRunner.ReservedTriggerIdKey] = triggerId.ToString() };

        await using var proxy = new WasmTriggerProxy(
            runtime, "/x/plugin.wasm", TriggerDescriptor(), config, "acme.trigger", PluginManifestPermissions.Empty,
            BuildScopeFactory(Substitute.For<IPluginHostServices>(), onContext: context => captured = context), NullLogger.Instance);
        await proxy.StartAsync(new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask), CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.InstanceId.Should().Be(triggerId);
        captured.PluginTypeId.Should().Be("acme.trigger");
        captured.PluginInstanceId.Should().BeNull("a trigger id is no row of plugin_instances");
    }

    [Fact]
    public async Task An_armed_trigger_reports_the_grant_its_module_was_loaded_with()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        var requested = new PluginManifestPermissions(
            [PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound],
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        var (scopes, _, built) = BuildRealHostScopeFactory();
        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask);

        await using var proxy = new WasmTriggerProxy(
            runtime, "/x/plugin.wasm", TriggerDescriptor(), new Dictionary<string, string>(),
            "acme.trigger", requested, scopes, NullLogger.Instance);

        ((IGrantScopedPlugin)proxy).GrantSnapshot.Should().BeNull("a proxy that has not started holds no grant");

        await proxy.StartAsync(ctx, CancellationToken.None);

        var host = built();
        host.Should().NotBeNull();
        ((IGrantScopedPlugin)proxy).GrantSnapshot.Should().BeSameAs(PluginGrantSnapshot.Of(host),
            "the sweep compares the row against the grant the module was loaded with");
        ((IGrantScopedPlugin)proxy).GrantSnapshot!.Effective.Codes.Should()
            .BeEquivalentTo([PluginPermissions.DevicesRead], "the stub row is what the facade was wired with");

        await proxy.StopAsync(CancellationToken.None);

        ((IGrantScopedPlugin)proxy).GrantSnapshot.Should().BeNull("a stopped proxy is not armed on any grant");
    }

    [Fact]
    public async Task A_fallback_arm_is_provisional_and_retries_repository_resolution()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        var (scopes, _, _) = BuildRealHostScopeFactory(registerDatabase: false);
        await using var proxy = new WasmTriggerProxy(runtime, "/x/plugin.wasm", TriggerDescriptor(),
            new Dictionary<string, string>(), "acme.trigger",
            new PluginManifestPermissions([PluginPermissions.DevicesRead], [], [], []), scopes, NullLogger.Instance);
        await proxy.StartAsync(new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask), CancellationToken.None);

        var snapshot = ((IGrantScopedPlugin)proxy).GrantSnapshot;
        snapshot.Should().NotBeNull();
        snapshot.IsProvisional.Should().BeTrue();
        snapshot.Effective.Codes.Should().BeEmpty("an unresolved arm must fail closed");
        Func<Task> resolve = async () => await snapshot.ResolveProvisionalAsync!(CancellationToken.None);
        await resolve.Should().ThrowAsync<InvalidOperationException>("the resolver must be wired even while its DB dependency is unavailable");
    }

    [Fact]
    public async Task StartAsync_strips_sensitive_config_fields_from_the_guest_kv()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");
        WasmModuleOptions? captured = null;
        runtime.LoadModule(Arg.Any<string>(), Arg.Do<WasmModuleOptions>(o => captured = o)).Returns(module);

        var descriptor = WasmDescriptorJson.Parse(
            "{\"schemaVersion\":\"1.0.0\",\"kind\":\"trigger\",\"displayName\":\"T\"," +
            "\"configSchema\":[{\"name\":\"apiKey\",\"label\":\"API Key\",\"type\":\"secret\",\"required\":true,\"sensitive\":true}," +
            "{\"name\":\"threshold\",\"label\":\"Threshold\",\"type\":\"number\",\"required\":false}]}");

        await using var proxy = new WasmTriggerProxy(
            runtime, "/x/plugin.wasm", descriptor,
            new Dictionary<string, string> { ["apiKey"] = "s3cr3t", ["threshold"] = "5" },
            "acme.trig", PluginManifestPermissions.Empty,
            BuildScopeFactory(Substitute.For<IPluginHostServices>()), NullLogger.Instance);
        await proxy.StartAsync(new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask), CancellationToken.None);

        captured!.SensitiveConfigKeys.Should().Contain("apiKey", "a Sensitive field must be stripped from the sandbox config KV");
        captured.SensitiveConfigKeys.Should().NotContain("threshold", "a non-sensitive field stays readable by the guest");
    }

    [Fact]
    public async Task A_device_state_event_that_the_guest_decides_to_fire_pushes_the_envelope_and_calls_FireAsync()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();

        Func<TypedDeviceSnapshot, CancellationToken, Task>? handler = null;
        feed.When(f => f.Subscribe(Arg.Any<Func<TypedDeviceSnapshot, CancellationToken, Task>>()))
            .Do(ci => handler = (Func<TypedDeviceSnapshot, CancellationToken, Task>)ci[0]);

        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("{\"kind\":\"trigger\"}");
        runtime.CallAsync(module, "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("{\"fire\":true}");

        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => { fired.TrySetResult(); return Task.CompletedTask; });

        await using var proxy = NewProxy(runtime, module, feed);
        await proxy.StartAsync(ctx, CancellationToken.None);

        handler.Should().NotBeNull();
        await handler!(Snapshot("lamp-1"), CancellationToken.None);
        await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await runtime.Received().CallAsync(
            module, "on_event",
            Arg.Is<string>(j => j.Contains("\"type\":\"device-state\"") && j.Contains("lamp-1") && !j.Contains("\"source\"")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_trigger_receives_only_the_device_state_its_grant_admits()
    {
        var climateId = Guid.NewGuid();
        var lockId = Guid.NewGuid();
        var singleton = new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("climate-1", new OwnedDevice(Guid.NewGuid(), climateId, "climate"));
        index.Upsert("lock-1", new OwnedDevice(Guid.NewGuid(), lockId, "lock"));
        var scoped = new PluginScopedTypedDeviceStateFeed(
            Guid.NewGuid(), PluginDeviceTypeScope.FromNames(["Climate"]), index, singleton, NullLogger.Instance);

        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");
        var climateDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(module, "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (call.ArgAt<string>(2).Contains("climate-1")) climateDelivered.TrySetResult();
                return Task.FromResult("{\"fire\":false}");
            });

        await using var proxy = NewProxy(runtime, module, scoped);
        await proxy.StartAsync(new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask), CancellationToken.None);

        await singleton.PublishAsync(
            new TypedDeviceSnapshot(lockId, "lock-1", "lock", true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch),
            CancellationToken.None);
        await singleton.PublishAsync(
            new TypedDeviceSnapshot(climateId, "climate-1", "climate", true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch),
            CancellationToken.None);
        await climateDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await runtime.DidNotReceive().CallAsync(
            module, "on_event", Arg.Is<string>(j => j.Contains("lock-1")), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_trigger_receives_device_state_only_when_its_grant_holds_devices_read(bool devicesReadGranted)
    {
        var lampId = Guid.NewGuid();
        var singleton = new SubscriptionCountingFeed(
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance));
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("lamp-1", new OwnedDevice(Guid.NewGuid(), lampId, "light"));
        string[] grantedCodes = devicesReadGranted ? [PluginPermissions.DevicesRead] : [];
        var scopes = BuildRealWiringScopeFactory(grantedCodes, singleton, index);
        var logger = new RecordingLogger();

        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.CallAsync(module, "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => { delivered.TrySetResult(); return Task.FromResult("{\"fire\":false}"); });

        await using var proxy = new WasmTriggerProxy(
            runtime, "/x/plugin.wasm", TriggerDescriptor(), new Dictionary<string, string>(), "acme.trigger",
            new PluginManifestPermissions([PluginPermissions.DevicesRead], [], ["Light"], []), scopes, logger);
        await proxy.StartAsync(new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask), CancellationToken.None);
        await singleton.PublishAsync(
            new TypedDeviceSnapshot(lampId, "lamp-1", "light", true, new Dictionary<string, JsonElement>(), DateTimeOffset.UnixEpoch),
            CancellationToken.None);

        if (devicesReadGranted)
        {
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            singleton.Subscriptions.Should().Be(1);
            logger.Warnings.Should().NotContain(m => m.Contains("without devices.read"));
        }
        else
        {
            singleton.Subscriptions.Should().Be(0, "a trigger without devices.read must not be subscribed to any device state");
            await runtime.DidNotReceive().CallAsync(module, "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>());
            logger.Warnings.Should().ContainSingle(m => m.Contains("'acme.trigger' armed without devices.read"));
        }
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> warnings = new();

        public IReadOnlyCollection<string> Warnings => warnings.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) warnings.Enqueue(formatter(state, exception));
        }
    }

    private static IServiceScopeFactory BuildRealWiringScopeFactory(
        IReadOnlyCollection<string> grantedCodes, ITypedDeviceStateFeed singleton, IPluginDeviceOwnershipIndex index)
    {
        var inner = new ServiceCollection();
        inner.AddLogging();
        var databaseName = Guid.NewGuid().ToString();
        inner.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        inner.AddSingleton(Substitute.For<IPluginInstanceManager>());
        var provider = inner.BuildServiceProvider();

        var ssrfOptions = Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Security.SsrfGuardOptions());
        var wiring = new DefaultSubFacadeWiring(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<StackExchange.Redis.IConnectionMultiplexer>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            singleton,
            index,
            new Reeve.Infrastructure.Security.SsrfGuard(ssrfOptions, NullLogger<Reeve.Infrastructure.Security.SsrfGuard>.Instance,
                Reeve.Infrastructure.Security.HostTlsTrust.None, Reeve.Infrastructure.Security.CertificateRejectionAlertReporter.None),
            ssrfOptions, Reeve.Infrastructure.Security.HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.Observation.IWorkloadObservationViews>(),
            new Reeve.Infrastructure.Security.OpenEgressAlerts(),
            Microsoft.Extensions.Options.Options.Create(new PluginEgressOptions()),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());

        var real = new PluginHostServicesFactory(
            grantStore: new FixedGrantStore(grantedCodes, ["Light"]),
            scopeFactory: provider.GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            cacheFactory: () => new MemoryCache(new MemoryCacheOptions()),
            subFacadeWiring: wiring,
            replicaIdentity: new ReplicaIdentity(envReplicaId: "replica-A", configuredReplicaId: null),
            knownSecretRegistry: new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs(call => real.CreateAsync(call.ArgAt<PluginHostServicesContext>(0), call.ArgAt<CancellationToken>(1)));
        var resolver = Substitute.For<IPluginSystemUserResolver>();
        resolver.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));

        var outer = new ServiceCollection();
        outer.AddLogging();
        var outerDatabase = Guid.NewGuid().ToString();
        outer.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(outerDatabase)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        outer.AddSingleton(hostFactory);
        outer.AddSingleton(resolver);
        return outer.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private sealed class FixedGrantStore(IReadOnlyCollection<string> codes, IReadOnlyCollection<string> deviceTypes) : IPluginGrantStore
    {
        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct)
            => Task.FromResult<
                (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
                 IReadOnlyCollection<string> Hosts)?>((codes, deviceTypes, Array.Empty<string>()));
    }

    private sealed class SubscriptionCountingFeed(InfrastructureTypedDeviceStateFeed inner) : ITypedDeviceStateFeed
    {
        private int subscriptions;

        public int Subscriptions => Volatile.Read(ref subscriptions);

        public void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler)
        {
            Interlocked.Increment(ref subscriptions);
            inner.Subscribe(handler);
        }

        public void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler)
        {
            Interlocked.Decrement(ref subscriptions);
            inner.Unsubscribe(handler);
        }

        public Task PublishAsync(TypedDeviceSnapshot snapshot, CancellationToken ct) => inner.PublishAsync(snapshot, ct);
    }

    private static IPluginHostServices HostWithDeviceRead(ITypedDeviceStateFeed grantedFeed)
    {
        var devices = Substitute.For<IDeviceReadAccess>();
        devices.TypedStateFeed.Returns(grantedFeed);
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IDeviceReadAccess>().Returns(devices);
        return host;
    }

    [Fact]
    public async Task A_no_fire_decision_does_not_call_FireAsync()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();

        Func<TypedDeviceSnapshot, CancellationToken, Task>? handler = null;
        feed.When(f => f.Subscribe(Arg.Any<Func<TypedDeviceSnapshot, CancellationToken, Task>>()))
            .Do(ci => handler = (Func<TypedDeviceSnapshot, CancellationToken, Task>)ci[0]);

        var secondCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");
        runtime.CallAsync(module, "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => { if (Interlocked.Increment(ref calls) == 2) secondCall.TrySetResult(); return Task.FromResult("{\"fire\":false}"); });

        var fireCount = 0;
        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => { Interlocked.Increment(ref fireCount); return Task.CompletedTask; });

        await using var proxy = NewProxy(runtime, module, feed);
        await proxy.StartAsync(ctx, CancellationToken.None);

        await handler!(Snapshot(), CancellationToken.None);
        await handler!(Snapshot(), CancellationToken.None);
        await secondCall.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fireCount.Should().Be(0);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("null")]
    public async Task A_malformed_or_null_decision_is_treated_as_no_fire(string response)
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();

        Func<TypedDeviceSnapshot, CancellationToken, Task>? handler = null;
        feed.When(f => f.Subscribe(Arg.Any<Func<TypedDeviceSnapshot, CancellationToken, Task>>()))
            .Do(ci => handler = (Func<TypedDeviceSnapshot, CancellationToken, Task>)ci[0]);

        var secondCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");
        runtime.CallAsync(module, "on_event", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => { if (Interlocked.Increment(ref calls) == 2) secondCall.TrySetResult(); return Task.FromResult(response); });

        var fireCount = 0;
        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => { Interlocked.Increment(ref fireCount); return Task.CompletedTask; });

        await using var proxy = NewProxy(runtime, module, feed);
        await proxy.StartAsync(ctx, CancellationToken.None);

        await handler!(Snapshot(), CancellationToken.None);
        await handler!(Snapshot(), CancellationToken.None);
        await secondCall.Task.WaitAsync(TimeSpan.FromSeconds(5));
        fireCount.Should().Be(0);
    }

    [Fact]
    public async Task StopAsync_unsubscribes_from_the_feed()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask);

        await using var proxy = NewProxy(runtime, module, feed);
        await proxy.StartAsync(ctx, CancellationToken.None);
        await proxy.StopAsync(CancellationToken.None);

        feed.Received(1).Unsubscribe(Arg.Any<Func<TypedDeviceSnapshot, CancellationToken, Task>>());
    }

    [Fact]
    public async Task Stop_then_Start_re_arms_the_proxy()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask);

        await using var proxy = NewProxy(runtime, module, feed);
        await proxy.StartAsync(ctx, CancellationToken.None);
        await proxy.StopAsync(CancellationToken.None);
        var restart = async () => await proxy.StartAsync(ctx, CancellationToken.None);

        await restart.Should().NotThrowAsync();
        feed.Received(2).Subscribe(Arg.Any<Func<TypedDeviceSnapshot, CancellationToken, Task>>());
    }

    [Fact]
    public async Task A_second_StartAsync_without_Stop_throws()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask);

        await using var proxy = NewProxy(runtime, module, feed);
        await proxy.StartAsync(ctx, CancellationToken.None);
        var secondStart = async () => await proxy.StartAsync(ctx, CancellationToken.None);

        await secondStart.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task StartAsync_fails_fast_when_describe_throws_and_does_not_subscribe()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new WasmInvocationException("cannot instantiate"));

        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask);

        await using var proxy = NewProxy(runtime, module, feed);
        var start = async () => await proxy.StartAsync(ctx, CancellationToken.None);

        await start.Should().ThrowAsync<WasmInvocationException>();
        feed.Received(0).Subscribe(Arg.Any<Func<TypedDeviceSnapshot, CancellationToken, Task>>());
    }

    [Fact]
    public async Task StopAsync_evicts_the_module()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask);

        await using var proxy = NewProxy(runtime, module, feed);
        await proxy.StartAsync(ctx, CancellationToken.None);
        await proxy.StopAsync(CancellationToken.None);

        runtime.Received(1).Evict(module);
    }

    [Fact]
    public async Task DisposeAsync_evicts_the_module()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask);

        await using var proxy = NewProxy(runtime, module, feed);
        await proxy.StartAsync(ctx, CancellationToken.None);
        await proxy.DisposeAsync();

        runtime.Received(1).Evict(module);
    }

    [Fact]
    public async Task Stop_then_Dispose_evicts_once()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();
        runtime.CallAsync(module, "describe", Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("{}");

        var ctx = new TriggerContext(Guid.NewGuid(), (_, _, _) => Task.CompletedTask);

        await using var proxy = NewProxy(runtime, module, feed);
        await proxy.StartAsync(ctx, CancellationToken.None);
        await proxy.StopAsync(CancellationToken.None);
        await proxy.DisposeAsync();

        runtime.Received(1).Evict(module);
    }

    [Fact]
    public async Task Dispose_without_Start_evicts_nothing()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var feed = Substitute.For<ITypedDeviceStateFeed>();

        var proxy = NewProxy(runtime, module, feed);
        await proxy.DisposeAsync();

        runtime.DidNotReceive().Evict(Arg.Any<IWasmModule>());
    }
}
