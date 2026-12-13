using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginEgressWiringTests
{
    private const string LanTarget = "10.255.255.1";

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData(null, false)]
    public void The_tightening_binds_from_configuration(string? value, bool expected)
    {
        var values = new Dictionary<string, string?>();
        if (value is not null)
            values["Plugins:Egress:LanOnlyThroughOwnerAddresses"] = value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        using var provider = new ServiceCollection().AddPluginsOptions(config).BuildServiceProvider();

        provider.GetRequiredService<IOptions<PluginEgressOptions>>().Value.LanOnlyThroughOwnerAddresses.Should().Be(expected);
    }

    private static HttpClient PluginClient(bool lanOnlyThroughOwnerAddresses, IEgressAllowlistProvider? operatorAllowlist = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        if (operatorAllowlist is not null)
            services.AddSingleton(operatorAllowlist);
        var provider = services.BuildServiceProvider();
        var ssrfOptions = Options.Create(new SsrfGuardOptions { ConnectTimeout = TimeSpan.FromSeconds(1) });
        var wiring = ActivatorUtilities.CreateInstance<DefaultSubFacadeWiring>(provider,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IConnectionMultiplexer>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None,
                allowlistProvider: operatorAllowlist),
            ssrfOptions, HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new OpenEgressAlerts(),
            Options.Create(new PluginEgressOptions { LanOnlyThroughOwnerAddresses = lanOnlyThroughOwnerAddresses }),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
        var bag = wiring.Wire(
            [PluginPermissions.HttpOutbound], PluginDeviceTypeScope.AllTypes,
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens([LanTarget])),
            new PluginHostServicesContext(PluginHostServicesFlow.SteadyState, Guid.NewGuid(), true, RepositoryId: Guid.NewGuid(),
                PluginTypeId: "p.type", Requested: PluginManifestPermissions.Empty, SystemUserId: Guid.NewGuid(),
                Logger: NullLogger.Instance));
        return ((IHttpEgress)bag[typeof(IHttpEgress)]).CreateHttpClient();
    }

    private sealed class RecordingBlockedEgress : IBlockedEgressRecorder
    {
        public List<BlockedEgressSignal> Signals { get; } = [];

        public void Record(BlockedEgressSignal signal) => Signals.Add(signal);
    }

    [Theory]
    [InlineData(PluginHostServicesFlow.ConfigFlow, false)]
    [InlineData(PluginHostServicesFlow.SteadyState, false)]
    [InlineData(PluginHostServicesFlow.SteadyState, true)]
    [InlineData(PluginHostServicesFlow.Repair, true)]
    public void A_refused_host_is_attributed_to_an_instance_only_when_the_context_says_its_id_is_one(
        PluginHostServicesFlow flow, bool idIsPluginInstance)
    {
        var (signal, subjectId) = RefuseHost(flow, idIsPluginInstance);

        signal.PluginTypeId.Should().Be("p.type");
        signal.PluginInstanceId.Should().Be(idIsPluginInstance ? subjectId : null);
        EgressAlertFingerprint.TryCreate(signal)!.Parameters.ContainsKey("pluginInstanceId").Should().Be(idIsPluginInstance);
        if (!idIsPluginInstance)
        {
            EgressAlertFingerprint.TryCreate(signal)!.Parameters["subsystem"].Should().Be("plugin:p.type");
        }
    }

    private static (BlockedEgressSignal Signal, Guid SubjectId) RefuseHost(PluginHostServicesFlow flow, bool idIsPluginInstance)
    {
        var recorder = new RecordingBlockedEgress();
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        services.AddSingleton<IBlockedEgressRecorder>(recorder);
        var provider = services.BuildServiceProvider();
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var wiring = ActivatorUtilities.CreateInstance<DefaultSubFacadeWiring>(provider,
            provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IConnectionMultiplexer>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None),
            ssrfOptions, HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new OpenEgressAlerts(),
            Options.Create(new PluginEgressOptions()),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
        var subjectId = Guid.NewGuid();
        var bag = wiring.Wire(
            [PluginPermissions.HttpOutbound], PluginDeviceTypeScope.AllTypes,
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["granted.example.test"])),
            new PluginHostServicesContext(flow, subjectId, idIsPluginInstance, RepositoryId: Guid.NewGuid(),
                PluginTypeId: "p.type", Requested: PluginManifestPermissions.Empty, SystemUserId: Guid.NewGuid(),
                Logger: NullLogger.Instance));

        ((PluginEgressGate)bag[typeof(PluginEgressGate)]).HostRefused("elsewhere.invalid", 443);

        return (recorder.Signals.Should().ContainSingle().Subject, subjectId);
    }

    private static SsrfBlockedException? BlockIn(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is SsrfBlockedException blocked)
                return blocked;
        }
        return null;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task The_wired_plugin_client_refuses_a_fixed_name_on_the_lan_only_when_the_tightening_is_on(
        bool lanOnlyThroughOwnerAddresses, bool refusedByGuard)
    {
        using var client = PluginClient(lanOnlyThroughOwnerAddresses);

        Exception? error = null;
        try
        {
            using var response = await client.GetAsync($"http://{LanTarget}:9/");
        }
        catch (Exception ex)
        {
            error = ex;
        }

        var block = BlockIn(error);
        if (refusedByGuard)
            block.Should().NotBeNull().And.Match<SsrfBlockedException>(b => b.Reason == SsrfBlockReason.BlockedPrivateIp);
        else
            block.Should().BeNull("with the tightening off a granted LAN address is dialled");
    }

    [Fact]
    public async Task An_operator_host_or_private_host_entry_does_not_widen_the_plugin_grant()
    {
        const string OperatorHost = "nas.operator.example";
        var operatorAllowlist = Reeve.Infrastructure.Tests.Security.TestEgressAllowlistProvider.FromOptions(
            new Reeve.Infrastructure.Tests.Security.TestAllowlist { AllowedHosts = { OperatorHost }, AllowedPrivateHosts = { OperatorHost } });
        using var client = PluginClient(lanOnlyThroughOwnerAddresses: false, operatorAllowlist);

        var outsideGrant = () => client.GetAsync($"http://{OperatorHost}/");
        (await outsideGrant.Should().ThrowAsync<PluginEgressNotAllowedException>()).Which.Host.Should().Be(OperatorHost);

        Exception? granted = null;
        try
        {
            using var response = await client.GetAsync($"http://{LanTarget}:9/");
        }
        catch (Exception ex)
        {
            granted = ex;
        }
        granted.Should().NotBeOfType<PluginEgressNotAllowedException>("the plugin's own grant still admits its host");
        BlockIn(granted).Should().BeNull("a granted LAN address is dialled");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Version? Version { get; private set; }

        public HttpVersionPolicy? Policy { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Version = request.Version;
            Policy = request.VersionPolicy;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    [Theory]
    [InlineData(3, 0, HttpVersionPolicy.RequestVersionExact, 2, 0, HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData(1, 1, HttpVersionPolicy.RequestVersionOrHigher, 2, 0, HttpVersionPolicy.RequestVersionOrLower)]
    [InlineData(2, 0, HttpVersionPolicy.RequestVersionExact, 2, 0, HttpVersionPolicy.RequestVersionExact)]
    [InlineData(1, 1, HttpVersionPolicy.RequestVersionOrLower, 1, 1, HttpVersionPolicy.RequestVersionOrLower)]
    public async Task A_plugin_request_never_reaches_the_guarded_handler_able_to_use_quic(
        int major, int minor, HttpVersionPolicy policy, int sentMajor, int sentMinor, HttpVersionPolicy sentPolicy)
    {
        var inner = new RecordingHandler();
        var egress = new PooledHttpEgress(
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens([PluginHostScope.AnyHostToken])), "p.type",
            NullLogger.Instance, Substitute.For<IHttpCallSink>(), inner, _ => inner,
            new PluginEgressOptions().MaxResponseContentBufferBytes);
        using var client = egress.CreateHttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.test/")
        {
            Version = new Version(major, minor),
            VersionPolicy = policy,
        };

        using var response = await client.SendAsync(request);

        inner.Version.Should().Be(new Version(sentMajor, sentMinor));
        inner.Policy.Should().Be(sentPolicy);
    }
}
