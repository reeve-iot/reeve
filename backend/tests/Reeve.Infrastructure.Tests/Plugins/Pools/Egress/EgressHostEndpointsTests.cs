using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Egress;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

public sealed class EgressHostEndpointsTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset At = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_granted_host_is_admitted_and_nothing_is_recorded()
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test");

        var answer = await rig.AdmitAsync(instance.InstanceId, "api.example.test", 443);

        answer.Admitted.Should().BeTrue();
        rig.Blocked.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_outside_the_grant_is_not_admitted_and_is_recorded()
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test");

        var answer = await rig.AdmitAsync(instance.InstanceId, "other.invalid", 8443);

        answer.Admitted.Should().BeFalse();
        var signal = rig.Blocked.Signals.Should().ContainSingle().Which;
        signal.Reason.Should().Be(PluginHttpCallSink.PluginHostNotAllowlistedReason);
        signal.Host.Should().Be("other.invalid");
        signal.Port.Should().Be(8443);
        signal.PluginInstanceId.Should().Be(instance.InstanceId);
        signal.PluginTypeId.Should().Be(EndpointRig.PluginType);
    }

    [Theory]
    [InlineData("", 443)]
    [InlineData("   ", 443)]
    [InlineData("api.example.test", 0)]
    [InlineData("api.example.test", -1)]
    [InlineData("api.example.test", 65536)]
    public async Task A_question_with_an_empty_host_or_a_port_out_of_range_is_refused_argument_invalid(string host, int port)
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test");

        var act = () => rig.AdmitAsync(instance.InstanceId, host, port);

        (await act.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        rig.Blocked.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_without_http_outbound_is_refused_facade_not_granted()
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithoutGate();

        var admit = () => rig.AdmitAsync(instance.InstanceId, "api.example.test", 443);
        var rejected = () => rig.RejectedAsync(Rejection(instance.InstanceId));
        var accepted = () => rig.AcceptedAsync(instance.InstanceId, "api.example.test");

        (await admit.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        (await rejected.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        (await accepted.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
        rig.Sink.Reports.Should().BeEmpty();
        rig.Sink.AcceptedHosts.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_bound_to_another_replica_is_refused_instance_unknown()
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test", PoolReplicaId.New());
        var unbound = Guid.NewGuid();

        var calls = new Func<Task>[]
        {
            () => rig.AdmitAsync(instance.InstanceId, "api.example.test", 443),
            () => rig.RootsAsync(instance.InstanceId),
            () => rig.RejectedAsync(Rejection(instance.InstanceId)),
            () => rig.AcceptedAsync(instance.InstanceId, "api.example.test"),
            () => rig.AdmitAsync(unbound, "api.example.test", 443),
            () => rig.RootsAsync(unbound),
        };

        foreach (var call in calls)
        {
            (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        }

        rig.Sink.Reports.Should().BeEmpty();
        rig.Blocked.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task The_roots_are_the_operators_listed_certificates()
    {
        using var first = NewRoot("CN=First Root");
        using var second = NewRoot("CN=Second Root");
        var listed = first.ExportCertificatePem() + "\n" + second.ExportCertificatePem();
        await using var rig = await EndpointRig.StartAsync(listed);
        var instance = rig.BindWithoutGate();

        var answer = await rig.RootsAsync(instance.InstanceId);

        var roots = new X509Certificate2Collection();
        roots.ImportFromPem(answer.CertificatesPem);
        roots.Select(root => root.Thumbprint).Should().Equal(first.Thumbprint, second.Thumbprint);
    }

    [Fact]
    public async Task No_listed_certificate_answers_an_empty_text()
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test");

        var answer = await rig.RootsAsync(instance.InstanceId);

        answer.CertificatesPem.Should().BeEmpty();
    }

    [Fact]
    public async Task A_rejection_is_reported_under_the_instances_subsystem_with_the_normalized_host()
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test");
        var request = Rejection(instance.InstanceId) with { Host = " API.Example.TEST. " };

        await rig.RejectedAsync(request);

        var report = rig.Sink.Reports.Should().ContainSingle().Which;
        report.Subsystem.Should().Be($"plugin:{EndpointRig.PluginType}:{instance.InstanceId:N}");
        report.Host.Should().Be("api.example.test");
        report.Rejection.Should().BeEquivalentTo(
            new TlsRejection(
                request.Issuer, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch,
                request.ChainStatus, request.Subject, request.NotBefore, request.NotAfter, request.ThumbprintSha256),
            options => options.ComparingRecordsByMembers());
    }

    [Fact]
    public async Task A_rejection_with_an_empty_host_is_reported_as_unknown()
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test");

        await rig.RejectedAsync(Rejection(instance.InstanceId) with { Host = "" });

        rig.Sink.Reports.Should().ContainSingle().Which.Host.Should().Be("unknown");
    }

    [Fact]
    public async Task An_accepted_host_reaches_the_sink_only_while_rejections_are_open()
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test");

        await rig.AcceptedAsync(instance.InstanceId, "API.example.test");
        rig.Sink.AcceptedHosts.Should().BeEmpty();

        rig.Sink.HasOpenRejections = true;
        await rig.AcceptedAsync(instance.InstanceId, "API.example.test");

        rig.Sink.AcceptedHosts.Should().ContainSingle().Which.Should().Be(($"plugin:{EndpointRig.PluginType}:{instance.InstanceId:N}", "api.example.test"));
    }

    [Fact]
    public async Task An_acceptance_with_an_empty_host_is_refused_argument_invalid()
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test");
        rig.Sink.HasOpenRejections = true;

        var act = () => rig.AcceptedAsync(instance.InstanceId, "");

        (await act.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        rig.Sink.AcceptedHosts.Should().BeEmpty();
    }

    public static TheoryData<string, Func<TlsRejectedRequest, TlsRejectedRequest>> Oversized => new()
    {
        { "host", request => request with { Host = new string('h', EgressHostEndpoints.MaxHostLength + 1) } },
        { "issuer", request => request with { Issuer = new string('i', EgressHostEndpoints.MaxCertificateTextLength + 1) } },
        { "subject", request => request with { Subject = new string('s', EgressHostEndpoints.MaxCertificateTextLength + 1) } },
        { "thumbprint", request => request with { ThumbprintSha256 = new string('a', EgressHostEndpoints.MaxThumbprintLength + 1) } },
        { "one chain status", request => request with { ChainStatus = [new string('c', EgressHostEndpoints.MaxChainStatusLength + 1)] } },
        { "too many chain statuses", request => request with { ChainStatus = Enumerable.Repeat("PartialChain", EgressHostEndpoints.MaxChainStatusCount + 1).ToList() } },
        { "no policy error", request => request with { PolicyErrors = 0 } },
        { "unknown policy error bits", request => request with { PolicyErrors = 8 } },
        { "negative policy errors", request => request with { PolicyErrors = -1 } },
    };

    [Theory]
    [MemberData(nameof(Oversized))]
    public async Task A_rejection_beyond_the_bounds_is_refused_argument_invalid_and_not_reported(string member, Func<TlsRejectedRequest, TlsRejectedRequest> change)
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test");

        var act = () => rig.RejectedAsync(change(Rejection(instance.InstanceId)));

        (await act.Should().ThrowAsync<PoolCallException>($"the {member} is out of bounds")).Which.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        rig.Sink.Reports.Should().BeEmpty();
    }

    [Fact]
    public async Task A_rejection_at_the_bounds_is_reported()
    {
        await using var rig = await EndpointRig.StartAsync();
        var instance = rig.BindWithGate("*.example.test");
        var request = Rejection(instance.InstanceId) with
        {
            Host = new string('h', EgressHostEndpoints.MaxHostLength),
            Issuer = new string('i', EgressHostEndpoints.MaxCertificateTextLength),
            Subject = new string('s', EgressHostEndpoints.MaxCertificateTextLength),
            ThumbprintSha256 = new string('a', EgressHostEndpoints.MaxThumbprintLength),
            ChainStatus = Enumerable.Repeat(new string('c', EgressHostEndpoints.MaxChainStatusLength), EgressHostEndpoints.MaxChainStatusCount).ToList(),
        };

        await rig.RejectedAsync(request);

        rig.Sink.Reports.Should().ContainSingle();
    }

    private static TlsRejectedRequest Rejection(Guid instanceId) =>
        new(instanceId, "api.example.test", "CN=Issuer", 6, ["PartialChain", "UntrustedRoot"], "CN=Leaf", At, At.AddDays(90), "AB12CD");

    private static X509Certificate2 NewRoot(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.CreateSelfSigned(At.AddDays(-1), At.AddDays(30));
    }

    private sealed class EndpointRig : IAsyncDisposable
    {
        public const string PluginType = "p.type";

        private readonly SessionPair pair = new();
        private readonly PoolReplicaId replicaId = PoolReplicaId.New();
        private readonly PooledInstances instances = new();

        private EndpointRig(string? listedRoots)
        {
            new EgressHostEndpoints(
                new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance),
                Sink,
                Options.Create(new TlsOptions { TrustedCaCertificates = listedRoots })).Register(pair.A, replicaId);
        }

        public RecordingTlsSink Sink { get; } = new();

        public RecordingBlockedEgress Blocked { get; } = new();

        public static async Task<EndpointRig> StartAsync(string? listedRoots = null)
        {
            var rig = new EndpointRig(listedRoots);
            await rig.pair.StartAsync();
            return rig;
        }

        public PooledBinding BindWithGate(string grant, PoolReplicaId? replica = null)
        {
            var id = Guid.NewGuid();
            var gate = new PluginEgressGate(
                new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens([grant])), LanOnlyThroughOwnerAddresses: false),
                PluginType, id, NullLogger.Instance, new OpenEgressAlerts(), Blocked, 1024);
            var services = Substitute.For<IPluginHostServices>();
            services.TryGet<PluginEgressGate>().Returns(gate);
            return Bind(new PooledBinding(id, replica ?? replicaId, services));
        }

        public PooledBinding BindWithoutGate() =>
            Bind(new PooledBinding(Guid.NewGuid(), replicaId, Substitute.For<IPluginHostServices>()));

        public Task<EgressAdmitResponse> AdmitAsync(Guid instanceId, string host, int port) =>
            CallAsync(EgressTargets.Admit, new EgressAdmitRequest(instanceId, host, port), PoolEgressJson.Default.EgressAdmitRequest, PoolEgressJson.Default.EgressAdmitResponse);

        public Task<TlsRootsResponse> RootsAsync(Guid instanceId) =>
            CallAsync(EgressTargets.TlsRoots, new InstanceRef(instanceId), PoolPluginJson.Default.InstanceRef, PoolEgressJson.Default.TlsRootsResponse);

        public Task<PoolEmpty> RejectedAsync(TlsRejectedRequest request) =>
            CallAsync(EgressTargets.TlsRejected, request, PoolEgressJson.Default.TlsRejectedRequest, PoolProtocolJson.Default.PoolEmpty);

        public Task<PoolEmpty> AcceptedAsync(Guid instanceId, string host) =>
            CallAsync(EgressTargets.TlsAccepted, new TlsAcceptedRequest(instanceId, host), PoolEgressJson.Default.TlsAcceptedRequest, PoolProtocolJson.Default.PoolEmpty);

        public ValueTask DisposeAsync() => pair.DisposeAsync();

        private PooledBinding Bind(PooledBinding binding)
        {
            instances.Bind(binding);
            return binding;
        }

        private Task<TResponse> CallAsync<TRequest, TResponse>(
            string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo) =>
            pair.B.CallAsync(target, request, requestInfo, responseInfo, null, null, CancellationToken.None).WaitAsync(HangGuard);
    }

    private sealed class RecordingTlsSink : ITlsRejectionSink
    {
        private readonly object gate = new();
        private readonly List<ReportedRejection> reports = [];
        private readonly List<(string Subsystem, string Host)> accepted = [];

        public bool HasOpenRejections { get; set; }

        public IReadOnlyList<ReportedRejection> Reports
        {
            get
            {
                lock (gate)
                {
                    return [.. reports];
                }
            }
        }

        public IReadOnlyList<(string Subsystem, string Host)> AcceptedHosts
        {
            get
            {
                lock (gate)
                {
                    return [.. accepted];
                }
            }
        }

        public void Report(string subsystem, string host, TlsRejection rejection)
        {
            lock (gate)
            {
                reports.Add(new ReportedRejection(subsystem, host, rejection));
            }
        }

        public void Accepted(string subsystem, string host)
        {
            lock (gate)
            {
                accepted.Add((subsystem, host));
            }
        }
    }

    private sealed record ReportedRejection(string Subsystem, string Host, TlsRejection Rejection);
}
