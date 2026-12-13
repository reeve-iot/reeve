using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginEgressGateTests
{
    private const string PluginType = "p.type";

    private sealed class RecordingBlockedEgress : IBlockedEgressRecorder
    {
        public List<BlockedEgressSignal> Signals { get; } = [];

        public void Record(BlockedEgressSignal signal) => Signals.Add(signal);
    }

    private sealed record Rig(PluginEgressGate Gate, RecordingBlockedEgress Recorded, OpenEgressAlerts Alerts, RecordingLogger Logger, Guid InstanceId);

    private static Rig NewRig(params string[] granted) => NewRig(true, granted);

    private static Rig NewRig(bool subjectIsPluginInstance, params string[] granted)
    {
        var recorded = new RecordingBlockedEgress();
        var alerts = new OpenEgressAlerts();
        var logger = new RecordingLogger();
        var instanceId = Guid.NewGuid();
        var policy = new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(granted)), LanOnlyThroughOwnerAddresses: false);
        return new Rig(new PluginEgressGate(policy, PluginType, instanceId, subjectIsPluginInstance ? instanceId : null, logger, alerts, recorded, 1024), recorded, alerts, logger, instanceId);
    }

    [Fact]
    public void A_host_inside_the_grant_is_admitted_and_one_outside_is_not()
    {
        var rig = NewRig("*.example.test", "only443.example.test:443");

        rig.Gate.Admits("api.example.test", 8443).Should().BeTrue();
        rig.Gate.Admits("example.invalid", 443).Should().BeFalse();
        rig.Gate.Admits("only443.example.test", 443).Should().BeTrue();
        rig.Gate.Admits("only443.example.test", 80).Should().BeTrue("the wildcard entry covers every port of its hosts");
        rig.Gate.Admits("pinned.other.test", 80).Should().BeFalse();
    }

    [Fact]
    public void A_mixed_case_host_with_a_trailing_dot_is_admitted_by_a_wildcard()
    {
        var rig = NewRig("*.example.test");

        rig.Gate.Admits("API.Example.Test.", 443).Should().BeTrue();
    }

    [Fact]
    public void A_refused_mixed_case_host_is_recorded_and_logged_lowercased()
    {
        var rig = NewRig("*.example.test");

        rig.Gate.HostRefused("Elsewhere.INVALID", 443);

        rig.Recorded.Signals.Should().ContainSingle().Subject.Host.Should().Be("elsewhere.invalid");
        rig.Logger.Entries.Should().ContainSingle().Subject.Message.Should().Contain("host elsewhere.invalid denied");
    }

    [Fact]
    public void A_port_rule_admits_only_its_port()
    {
        var rig = NewRig("pinned.example.test:443");

        rig.Gate.Admits("pinned.example.test", 443).Should().BeTrue();
        rig.Gate.Admits("pinned.example.test", 80).Should().BeFalse();
    }

    [Fact]
    public void A_refused_host_is_recorded_with_the_plugin_the_instance_and_the_port()
    {
        var rig = NewRig("*.example.test");

        rig.Gate.HostRefused("elsewhere.invalid", 8443);

        var signal = rig.Recorded.Signals.Should().ContainSingle().Subject;
        signal.Host.Should().Be("elsewhere.invalid");
        signal.Port.Should().Be(8443);
        signal.Reason.Should().Be(PluginHttpCallSink.PluginHostNotAllowlistedReason);
        signal.Subsystem.Should().Be("plugin");
        signal.PluginTypeId.Should().Be(PluginType);
        signal.PluginInstanceId.Should().Be(rig.InstanceId);
        signal.ResolvedIp.Should().BeNull();
        var logged = rig.Logger.Entries.Should().ContainSingle().Subject;
        logged.Level.Should().Be(LogLevel.Warning);
        logged.Message.Should().Be($"Plugin '{PluginType}' egress to host elsewhere.invalid denied: not on the granted network allowlist.");
    }

    [Fact]
    public void A_refused_host_of_an_instance_keeps_its_fingerprint()
    {
        var rig = NewRig("*.example.test");

        rig.Gate.HostRefused("elsewhere.invalid", 8443);

        var raised = EgressAlertFingerprint.TryCreate(rig.Recorded.Signals.Should().ContainSingle().Subject)!;
        raised.Hash.Should().Be(EgressAlertFingerprint.TryCreate("plugin", rig.InstanceId, "elsewhere.invalid", 8443)!.Hash);
        raised.Parameters["pluginInstanceId"].Should().Be(rig.InstanceId.ToString("D"));
    }

    [Fact]
    public void A_refused_host_of_a_type_scope_is_recorded_with_its_type_and_no_instance()
    {
        var rig = NewRig(false, "*.example.test");

        rig.Gate.HostRefused("elsewhere.invalid", 8443);
        rig.Gate.AddressRefused(new SsrfBlockedException(SsrfBlockReason.BlockedPrivateIp, "api.example.test", 443, IPAddress.Parse("192.0.2.7"), "blocked"));

        rig.Recorded.Signals.Should().HaveCount(2).And.OnlyContain(signal =>
            signal.Subsystem == "plugin" && signal.PluginTypeId == PluginType && signal.PluginInstanceId == null);
        rig.Recorded.Signals.Select(signal => EgressAlertFingerprint.TryCreate(signal)!.Parameters.ContainsKey("pluginInstanceId"))
            .Should().AllBeEquivalentTo(false);
    }

    [Fact]
    public void A_later_allowed_call_of_the_type_clears_its_alert_and_no_other()
    {
        var rig = NewRig(false, "*.example.test");
        var policy = new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["*.example.test"])), LanOnlyThroughOwnerAddresses: false);
        var otherType = new PluginEgressGate(policy, "other.type", Guid.NewGuid(), null, rig.Logger, rig.Alerts, rig.Recorded, 1024);
        var instance = new PluginEgressGate(policy, PluginType, Guid.NewGuid(), Guid.NewGuid(), rig.Logger, rig.Alerts, rig.Recorded, 1024);
        rig.Gate.HostRefused("a.example.test", 443);
        var denied = EgressAlertFingerprint.TryCreate(rig.Recorded.Signals.Single())!;
        rig.Alerts.MarkOpen(denied);

        otherType.Connected("a.example.test", 443);
        instance.Connected("a.example.test", 443);
        rig.Gate.Connected("a.example.test", 8443);
        rig.Alerts.Contains(denied).Should().BeTrue("another type, an instance and another port are other subjects");

        rig.Gate.Connected("a.example.test", 443);
        rig.Alerts.Contains(denied).Should().BeFalse();
    }

    [Fact]
    public void A_refused_address_is_recorded_with_its_reason_and_the_resolved_address()
    {
        var rig = NewRig("*.example.test");
        var blocked = new SsrfBlockedException(SsrfBlockReason.BlockedPrivateIp, "api.example.test", 443, IPAddress.Parse("192.0.2.7"), "blocked");

        rig.Gate.AddressRefused(blocked);

        var signal = rig.Recorded.Signals.Should().ContainSingle().Subject;
        signal.Reason.Should().Be(nameof(SsrfBlockReason.BlockedPrivateIp));
        signal.ResolvedIp.Should().Be("192.0.2.7");
        signal.Host.Should().Be("api.example.test");
        signal.Port.Should().Be(443);
        signal.Subsystem.Should().Be("plugin");
        signal.PluginTypeId.Should().Be(PluginType);
        signal.PluginInstanceId.Should().Be(rig.InstanceId);
    }

    [Fact]
    public void A_refused_address_is_recorded_with_a_lowercased_host()
    {
        var rig = NewRig("*.example.test");
        var blocked = new SsrfBlockedException(SsrfBlockReason.BlockedPrivateIp, "API.Example.TEST", 443, IPAddress.Parse("192.0.2.7"), "blocked");

        rig.Gate.AddressRefused(blocked);

        rig.Recorded.Signals.Should().ContainSingle().Subject.Host.Should().Be("api.example.test");
    }

    [Fact]
    public void A_connection_with_a_mixed_case_host_clears_the_open_alert_of_the_lowercased_host()
    {
        var rig = NewRig("*.example.test");
        var alert = EgressAlertFingerprint.TryCreate("plugin", rig.InstanceId, "a.example.test", 443)!;
        rig.Alerts.MarkOpen(alert);

        rig.Gate.Connected("A.Example.TEST", 443);

        rig.Alerts.Contains(alert).Should().BeFalse();
    }

    [Fact]
    public void A_closed_connection_with_a_mixed_case_host_is_logged_lowercased()
    {
        var rig = NewRig("*.example.test");

        rig.Gate.ConnectionClosed("A.Example.TEST", 443, TimeSpan.FromMilliseconds(5), 1, 2);

        rig.Logger.Entries.Should().ContainSingle().Subject.Message
            .Should().Be("Plugin connection a.example.test:443 closed after 5ms, 1 bytes sent, 2 bytes received");
    }

    [Fact]
    public void A_connection_clears_the_open_alert_of_its_host_and_port_only()
    {
        var rig = NewRig("*.example.test");
        var covered = EgressAlertFingerprint.TryCreate("plugin", rig.InstanceId, "a.example.test", 443)!;
        var otherPort = EgressAlertFingerprint.TryCreate("plugin", rig.InstanceId, "a.example.test", 8443)!;
        var otherHost = EgressAlertFingerprint.TryCreate("plugin", rig.InstanceId, "b.example.test", 443)!;
        rig.Alerts.MarkOpen(covered);
        rig.Alerts.MarkOpen(otherPort);
        rig.Alerts.MarkOpen(otherHost);

        rig.Gate.Connected("a.example.test", 443);

        rig.Alerts.Contains(covered).Should().BeFalse();
        rig.Alerts.Contains(otherPort).Should().BeTrue();
        rig.Alerts.Contains(otherHost).Should().BeTrue();
    }

    [Fact]
    public void A_closed_connection_is_logged_with_its_bytes_in_each_direction()
    {
        var rig = NewRig("*.example.test");

        rig.Gate.ConnectionClosed("a.example.test", 443, TimeSpan.FromMilliseconds(1500), 11, 22);

        var logged = rig.Logger.Entries.Should().ContainSingle().Subject;
        logged.Level.Should().Be(LogLevel.Information);
        logged.Message.Should().Be("Plugin connection a.example.test:443 closed after 1500ms, 11 bytes sent, 22 bytes received");
    }

    [Theory]
    [InlineData(PluginPermissions.HttpOutbound, true)]
    [InlineData(PluginPermissions.Cache, false)]
    public void The_gate_is_in_the_host_services_exactly_when_http_outbound_is_granted(string permission, bool expected)
    {
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var wiring = new DefaultSubFacadeWiring(
            scopeFactory,
            Substitute.For<IConnectionMultiplexer>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new PluginDeviceOwnershipIndex(),
            new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None),
            ssrfOptions,
            HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new OpenEgressAlerts(),
            Options.Create(new PluginEgressOptions { MaxResponseContentBufferBytes = 2048 }),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Receiver(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Rule(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds.NoForeignFeeds.Registry());
        var instanceId = Guid.NewGuid();

        var bag = wiring.Wire(
            [permission], PluginDeviceTypeScope.AllTypes, PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["a.example.test"])),
            new PluginHostServicesContext(PluginHostServicesFlow.SteadyState, instanceId, true, RepositoryId: Guid.NewGuid(),
                PluginTypeId: PluginType, Requested: PluginManifestPermissions.Empty, SystemUserId: Guid.NewGuid(),
                Logger: NullLogger.Instance));

        bag.ContainsKey(typeof(PluginEgressGate)).Should().Be(expected);
        if (expected)
        {
            var gate = (PluginEgressGate)bag[typeof(PluginEgressGate)];
            gate.Admits("a.example.test", 443).Should().BeTrue();
            gate.Admits("b.example.test", 443).Should().BeFalse();
            gate.MaxResponseContentBufferBytes.Should().Be(2048);
        }
    }
}
