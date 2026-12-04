using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Onboarding;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledProviderContractsTests
{
    private const string Passcode = "20202021-passcode-marker";

    private static readonly OnboardingResult Result = new(new NetworkLocation("192.0.2.10", 5540), Passcode, new DeviceDescriptor(4660, 22, 257));

    public static TheoryData<string> Statuses => new(Enum.GetNames<CommissionStatus>());

    private static async Task<PooledRig.RigInstance> StartedAsync(PooledRig rig, params (string Key, string Value)[] config)
    {
        var instance = rig.NewInstance(config);
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        return instance;
    }

    private static async Task<PooledPlugin> StartedWithBudgetsAsync(PooledRig rig, DeviceOnboardingServiceOptions options, params (string Key, string Value)[] config)
    {
        var factory = new PooledPluginFactory(
            rig.Descriptor,
            PoolFixtureAssemblies.PathOf("PluginForPool"),
            "sha",
            rig.Replicas,
            new PoolCalls(() => rig.Replicas),
            rig.Bindings,
            rig.Time,
            PooledEgressParts.WithoutGates,
            NullLoggerFactory.Instance,
            TimeSpan.FromSeconds(3),
            PooledTestBudgets.With(options),
            rig.Handles,
            10_000);
        var plugin = (PooledPlugin)factory.Create(Guid.NewGuid(), config.ToDictionary(pair => pair.Key, pair => pair.Value), PoolHostFakes.Create().Host);
        await plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        return plugin;
    }

    private static PoolSessionOptions NoHeartbeats => new() { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) };

    [Fact]
    public async Task A_proxy_exists_only_for_a_contract_the_pool_listed()
    {
        await using var rig = await PooledRig.StartAsync();
        var full = await StartedAsync(rig);
        var bare = rig.NewBareInstance();
        await bare.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the bare instance to start");

        full.Plugin.TryGetCapability<IDiscoveryProvider>().Should().BeOfType<PooledDiscoveryProvider>();
        full.Plugin.TryGetCapability<IDeviceOnboardingProvider>().Should().BeOfType<PooledOnboardingProvider>();
        full.Plugin.TryGetCapability<IHttpEndpointPlugin>().Should().BeOfType<PooledHttpEndpoint>();
        bare.Plugin.TryGetCapability<IDiscoveryProvider>().Should().BeNull();
        bare.Plugin.TryGetCapability<IDeviceOnboardingProvider>().Should().BeNull();
        bare.Plugin.TryGetCapability<IHttpEndpointPlugin>().Should().BeNull();
    }

    [Fact]
    public async Task A_copy_that_is_not_started_answers_no_proxy()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();

        instance.Plugin.TryGetCapability<IDiscoveryProvider>().Should().BeNull();
        instance.Plugin.TryGetCapability<IDeviceOnboardingProvider>().Should().BeNull();
        instance.Plugin.TryGetCapability<IHttpEndpointPlugin>().Should().BeNull();
    }

    [Fact]
    public async Task The_onboarding_proxy_is_the_same_object_on_every_lookup()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);

        instance.Plugin.TryGetCapability<IDeviceOnboardingProvider>().Should().BeSameAs(instance.Plugin.TryGetCapability<IDeviceOnboardingProvider>());
        instance.Plugin.TryGetCapability<IDiscoveryProvider>().Should().BeSameAs(instance.Plugin.TryGetCapability<IDiscoveryProvider>());
        instance.Plugin.TryGetCapability<IHttpEndpointPlugin>().Should().BeSameAs(instance.Plugin.TryGetCapability<IHttpEndpointPlugin>());
    }

    [Fact]
    public async Task The_provider_type_the_kind_and_the_display_name_come_from_the_facts_without_a_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);

        var discovery = instance.Plugin.TryGetCapability<IDiscoveryProvider>()!;
        var onboarding = instance.Plugin.TryGetCapability<IDeviceOnboardingProvider>()!;

        discovery.ProviderType.Should().Be("fixture-mdns");
        onboarding.OnboardingKind.Should().Be("fixture-kind");
        onboarding.DisplayName.Should().Be("Fixture onboarding");
        rig.Calls.Targets.Should().NotContain([DiscoveryTargets.Discover, OnboardingTargets.Context, OnboardingTargets.Complete, EndpointTargets.Handle]);
    }

    [Fact]
    public async Task A_discovery_comes_back_as_candidates_with_the_metadata_as_plain_values()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("discovery", "candidates"));
        var discovery = instance.Plugin.TryGetCapability<IDiscoveryProvider>()!;

        var found = await discovery.DiscoverAsync(CancellationToken.None).GuardedAsync("the discovery");

        found.Select(candidate => (candidate.Type, candidate.Identifier, candidate.SuggestedPluginTypeId)).Should().Equal(("mdns", "dev-1", "pool-fixture"), ("ssdp", "dev-2", null));
        var metadata = found[0].Metadata;
        metadata["host"].Should().Be("192.0.2.7");
        metadata["port"].Should().Be(8080L);
        metadata["ratio"].Should().Be(0.5);
        metadata["secure"].Should().Be(true);
        metadata["none"].Should().BeNull();
        metadata["nested"].Should().BeOfType<JsonElement>().Which.GetProperty("a").GetInt32().Should().Be(1);
        metadata["raw"].Should().BeOfType<JsonElement>().Which.GetArrayLength().Should().Be(2);
        found[1].Metadata.Should().BeEmpty();
        rig.Calls.OwnersOf(DiscoveryTargets.Discover).Should().OnlyContain(owner => owner == PoolOwners.Instance(instance.InstanceId));
        rig.Calls.OptionsOf(DiscoveryTargets.Discover).Single().Deadline.Should().Be(PooledCallBudgets.Discovery);
    }

    [Fact]
    public async Task Candidate_texts_are_cut_to_the_limit_before_the_backend_logs_or_stores_them()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("discovery", "huge"));
        var discovery = instance.Plugin.TryGetCapability<IDiscoveryProvider>()!;

        var found = await discovery.DiscoverAsync(CancellationToken.None).GuardedAsync("the discovery");

        var candidate = found.Single();
        candidate.Type.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
        candidate.Identifier.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
        candidate.SuggestedPluginTypeId.Should().HaveLength(PoolCallLimits.MaxErrorMessageLength);
    }

    [Fact]
    public async Task A_discovery_that_fails_in_the_plugin_throws_the_plugin_failure()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("discovery", "throw"));
        var discovery = instance.Plugin.TryGetCapability<IDiscoveryProvider>()!;

        var scan = () => discovery.DiscoverAsync(CancellationToken.None);

        (await scan.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Fact]
    public async Task A_discovery_that_hangs_ends_at_the_call_deadline_and_the_scan_goes_on()
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = await StartedAsync(rig, ("discovery", "wait"), ("probe", probe.Path));
        var hanging = instance.Plugin.TryGetCapability<IDiscoveryProvider>()!;
        var healthy = new CountingProvider("healthy");
        var audit = Substitute.For<IAuditWriter>();
        var service = DiscoveryServiceOf([hanging, healthy], audit);

        var armed = rig.Time.CreatedCount(PoolDeadlines.Call);

        var scan = service.RunScanAsync(null, CancellationToken.None);
        await Task.WhenAny(rig.Calls.WaitForCallAsync(DiscoveryTargets.Discover), scan).GuardedAsync("the scan to reach the pool");
        await probe.WaitForLineAsync("discover-waiting").GuardedAsync("the plugin to start the scan");
        scan.IsCompleted.Should().BeFalse("the scan must be waiting for the hanging discovery");
        await rig.Time.WaitForTimerAsync(PoolDeadlines.Call, armed + 1).GuardedAsync("the discovery deadline to be armed");
        rig.Time.Advance(PoolDeadlines.Call);
        await scan.GuardedAsync("the scan to end");

        healthy.Scans.Should().Be(1);
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "discovery.provider.error"),
            Arg.Any<CancellationToken>());
        await probe.WaitForLineAsync("discover-cancelled").GuardedAsync("the plugin to see the cancellation");
    }

    [Fact]
    public async Task The_onboarding_context_is_read_through_the_pool_with_and_without_a_dataset()
    {
        await using var rig = await PooledRig.StartAsync();
        var plain = await StartedAsync(rig);
        var threaded = await StartedAsync(rig, ("onboarding", "thread"));

        var none = await plain.Plugin.TryGetCapability<IDeviceOnboardingProvider>()!.GetContextAsync(CancellationToken.None).GuardedAsync("the plain context");
        var thread = await threaded.Plugin.TryGetCapability<IDeviceOnboardingProvider>()!.GetContextAsync(CancellationToken.None).GuardedAsync("the thread context");

        none.Thread.Should().BeNull();
        thread.Thread.Should().Be(new ThreadOperationalDataset("0e080000000000010000", "border-agent-1"));
        rig.Calls.OwnersOf(OnboardingTargets.Context).Should().OnlyContain(owner => owner != null);
    }

    [Fact]
    public async Task A_commission_carries_the_result_and_the_context_that_went_out()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("onboarding", "thread"), ("commission", "echo"));
        var onboarding = instance.Plugin.TryGetCapability<IDeviceOnboardingProvider>()!;

        var context = await onboarding.GetContextAsync(CancellationToken.None).GuardedAsync("the context");
        var commissioned = await onboarding.CompleteOnboardingAsync(Result, context, CancellationToken.None).GuardedAsync("the commission");

        commissioned.Should().Be(new CommissionResult("192.0.2.10:5540/4660-22-257", $"{Passcode}|0e080000000000010000|border-agent-1", CommissionStatus.Commissioned));
    }

    [Theory]
    [MemberData(nameof(Statuses))]
    public async Task Every_commission_status_reaches_the_caller_as_the_sdk_value(string status)
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("commission-status", status));

        var commissioned = await instance.Plugin.TryGetCapability<IDeviceOnboardingProvider>()!.CompleteOnboardingAsync(Result, new OnboardingContext(), CancellationToken.None).GuardedAsync("the commission");

        commissioned.Status.ToString().Should().Be(status);
    }

    [Fact]
    public async Task A_commission_that_fails_in_the_plugin_throws_a_failure_that_does_not_name_the_passcode()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("commission", "throw"));
        var onboarding = instance.Plugin.TryGetCapability<IDeviceOnboardingProvider>()!;

        var commission = () => onboarding.CompleteOnboardingAsync(Result, new OnboardingContext(), CancellationToken.None);

        var failure = (await commission.Should().ThrowAsync<PooledPluginCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Message.Should().NotContain(Passcode);
    }

    [Fact]
    public async Task The_onboarding_calls_carry_the_option_bounds_plus_the_slack()
    {
        await using var rig = await PooledRig.StartAsync();
        var options = new DeviceOnboardingServiceOptions { ProviderContextTimeout = TimeSpan.FromSeconds(40), ProviderCommissionTimeout = TimeSpan.FromMinutes(3) };
        var plugin = await StartedWithBudgetsAsync(rig, options);
        var onboarding = plugin.TryGetCapability<IDeviceOnboardingProvider>()!;

        await onboarding.GetContextAsync(CancellationToken.None).GuardedAsync("the context");
        await onboarding.CompleteOnboardingAsync(Result, new OnboardingContext(), CancellationToken.None).GuardedAsync("the commission");

        rig.Calls.OptionsOf(OnboardingTargets.Context).Single().Deadline.Should().Be(options.ProviderContextTimeout + PooledDeadlines.Slack);
        rig.Calls.OptionsOf(OnboardingTargets.Complete).Single().Deadline.Should().Be(options.ProviderCommissionTimeout + PooledDeadlines.Slack);
    }

    [Fact]
    public async Task An_operator_s_longer_commission_timeout_reaches_the_pool_call()
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var options = new DeviceOnboardingServiceOptions { ProviderCommissionTimeout = TimeSpan.FromMinutes(5) };
        var probe = rig.NewProbe();
        var plugin = await StartedWithBudgetsAsync(rig, options, ("commission", "wait"), ("probe", probe.Path));
        var onboarding = plugin.TryGetCapability<IDeviceOnboardingProvider>()!;
        var bound = options.ProviderCommissionTimeout + PooledDeadlines.Slack;

        var commission = onboarding.CompleteOnboardingAsync(Result, new OnboardingContext(), CancellationToken.None);
        await probe.WaitForLineAsync("commission-waiting").GuardedAsync("the plugin to start the commission");
        await rig.Time.WaitForTimerAsync(bound).GuardedAsync("the commission deadline to be armed");
        rig.Time.Advance(TimeSpan.FromMinutes(4));

        bound.Should().BeGreaterThan(PoolDeadlines.Call);
        rig.Calls.OptionsOf(OnboardingTargets.Complete).Single().Deadline.Should().Be(bound);
        commission.IsCompleted.Should().BeFalse();

        rig.Time.Advance(bound - TimeSpan.FromMinutes(4));

        await commission.Invoking(task => task).Should().ThrowAsync<TimeoutException>().GuardedAsync("the commission to end at its deadline");
    }

    [Fact]
    public async Task A_request_goes_through_the_pool_and_its_answer_comes_back_whole()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("http", "echo"));
        var endpoint = instance.Plugin.TryGetCapability<IHttpEndpointPlugin>()!;
        var request = new HttpEndpointRequest("POST", "/hook", "a=1", new Dictionary<string, string> { ["x-one"] = "1", ["accept"] = "text/plain" }, "payload");

        var answer = await endpoint.HandleRequestAsync(request, CancellationToken.None).GuardedAsync("the request");

        answer.Status.Should().Be(201);
        answer.Headers.Should().BeEquivalentTo(new Dictionary<string, string> { ["content-type"] = "text/plain", ["x-method"] = "POST" });
        answer.Body.Should().Be("POST|/hook|a=1|accept=text/plain,x-one=1|payload");
        rig.Calls.OptionsOf(EndpointTargets.Handle).Single().Deadline.Should().Be(PooledCallBudgets.HttpEndpoint);
        rig.Calls.OwnersOf(EndpointTargets.Handle).Should().OnlyContain(owner => owner == PoolOwners.Instance(instance.InstanceId));
    }

    [Fact]
    public async Task A_request_without_query_or_body_goes_through_without_them()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("http", "echo"));
        var endpoint = instance.Plugin.TryGetCapability<IHttpEndpointPlugin>()!;

        var answer = await endpoint.HandleRequestAsync(new HttpEndpointRequest("GET", "/", null, new Dictionary<string, string>(), null), CancellationToken.None).GuardedAsync("the request");

        answer.Body.Should().Be("GET|/|none||none");
    }

    [Fact]
    public async Task A_body_over_the_limit_is_answered_413_without_a_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("http", "length"));
        var endpoint = instance.Plugin.TryGetCapability<IHttpEndpointPlugin>()!;
        var body = new string('a', PoolPayloadLimits.MaxEndpointBodyBytes + 1);

        var answer = await endpoint.HandleRequestAsync(new HttpEndpointRequest("POST", "/hook", null, new Dictionary<string, string>(), body), CancellationToken.None).GuardedAsync("the request");

        answer.Status.Should().Be(413);
        answer.Headers.Should().BeEmpty();
        answer.Body.Should().BeNull();
        rig.Calls.CountOf(EndpointTargets.Handle).Should().Be(0);
    }

    [Fact]
    public async Task A_body_over_the_limit_in_utf8_bytes_is_answered_413_without_a_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("http", "length"));
        var endpoint = instance.Plugin.TryGetCapability<IHttpEndpointPlugin>()!;
        var body = new string('é', PoolPayloadLimits.MaxEndpointBodyBytes / 2 + 1);

        var answer = await endpoint.HandleRequestAsync(new HttpEndpointRequest("POST", "/hook", null, new Dictionary<string, string>(), body), CancellationToken.None).GuardedAsync("the request");

        body.Length.Should().BeLessThan(PoolPayloadLimits.MaxEndpointBodyBytes);
        answer.Status.Should().Be(413);
        rig.Calls.CountOf(EndpointTargets.Handle).Should().Be(0);
    }

    [Fact]
    public async Task A_body_at_the_limit_of_plain_text_reaches_the_plugin()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("http", "length"));
        var endpoint = instance.Plugin.TryGetCapability<IHttpEndpointPlugin>()!;
        var body = new string('a', PoolPayloadLimits.MaxEndpointBodyBytes);

        var answer = await endpoint.HandleRequestAsync(new HttpEndpointRequest("POST", "/hook", null, new Dictionary<string, string>(), body), CancellationToken.None).GuardedAsync("the request");

        answer.Status.Should().Be(200);
        answer.Body.Should().Be(PoolPayloadLimits.MaxEndpointBodyBytes.ToString());
        rig.Calls.CountOf(EndpointTargets.Handle).Should().Be(1);
    }

    [Fact]
    public async Task A_body_under_the_limit_that_overflows_the_frame_once_escaped_is_answered_413()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("http", "length"));
        var endpoint = instance.Plugin.TryGetCapability<IHttpEndpointPlugin>()!;
        var body = new string('\u0001', PoolPayloadLimits.MaxEndpointBodyBytes / 2);

        var answer = await endpoint.HandleRequestAsync(new HttpEndpointRequest("POST", "/hook", null, new Dictionary<string, string>(), body), CancellationToken.None).GuardedAsync("the request");

        answer.Status.Should().Be(413);
        answer.Headers.Should().BeEmpty();
        answer.Body.Should().BeNull();
        rig.Calls.CountOf(EndpointTargets.Handle).Should().Be(1);
    }

    [Fact]
    public async Task An_answer_over_the_frame_is_thrown_on()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("http", "huge"));
        var endpoint = instance.Plugin.TryGetCapability<IHttpEndpointPlugin>()!;

        var handle = () => endpoint.HandleRequestAsync(new HttpEndpointRequest("GET", "/", null, new Dictionary<string, string>(), null), CancellationToken.None);

        (await handle.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolCallCodes.ResponseTooLarge);
    }

    [Fact]
    public async Task A_request_the_plugin_fails_throws_the_plugin_failure()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig, ("http", "throw"));
        var endpoint = instance.Plugin.TryGetCapability<IHttpEndpointPlugin>()!;

        var handle = () => endpoint.HandleRequestAsync(new HttpEndpointRequest("GET", "/", null, new Dictionary<string, string>(), null), CancellationToken.None);

        (await handle.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.PluginFailed);
    }

    [Fact]
    public async Task After_a_pool_loss_every_provider_proxy_fails_pool_not_running_without_a_call()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = await StartedAsync(rig);
        var discovery = instance.Plugin.TryGetCapability<IDiscoveryProvider>()!;
        var onboarding = instance.Plugin.TryGetCapability<IDeviceOnboardingProvider>()!;
        var endpoint = instance.Plugin.TryGetCapability<IHttpEndpointPlugin>()!;
        await rig.LoseReplica();
        var before = rig.Calls.Targets.Count;

        var calls = new Func<Task>[]
        {
            () => discovery.DiscoverAsync(CancellationToken.None),
            () => onboarding.GetContextAsync(CancellationToken.None),
            () => onboarding.CompleteOnboardingAsync(Result, new OnboardingContext(), CancellationToken.None),
            () => endpoint.HandleRequestAsync(new HttpEndpointRequest("GET", "/", null, new Dictionary<string, string>(), null), CancellationToken.None),
        };

        foreach (var call in calls)
        {
            (await call.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        }

        rig.Calls.Targets.Should().HaveCount(before);
        discovery.ProviderType.Should().Be("fixture-mdns");
    }

    private static DiscoveryService DiscoveryServiceOf(IEnumerable<IDiscoveryProvider> providers, IAuditWriter audit)
    {
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(IAuditWriter)).Returns(audit);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(provider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetDiscoveryProviders().Returns(Array.Empty<IDiscoveryProvider>());
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var registry = new PluginRegistry(
            factories: new Dictionary<string, IPluginFactory>(),
            matcherIndex: new DiscoveryMatcherIndex(Array.Empty<DiscoveryMatcher>()),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        return new DiscoveryService(
            scopeFactory,
            providers,
            registry,
            instanceManager,
            Options.Create(new DiscoveryOptions()),
            new DomainMetrics(new UnmeteredFactory()),
            Substitute.For<ISafeModeState>(),
            clock,
            NullLogger<DiscoveryService>.Instance);
    }

    private sealed class CountingProvider(string type) : IDiscoveryProvider
    {
        private int scans;

        public int Scans => Volatile.Read(ref scans);

        public string ProviderType => type;

        public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref scans);
            return Task.FromResult<IReadOnlyList<DiscoveredCandidate>>([]);
        }
    }

    private sealed class UnmeteredFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in meters)
            {
                meter.Dispose();
            }
        }
    }
}
