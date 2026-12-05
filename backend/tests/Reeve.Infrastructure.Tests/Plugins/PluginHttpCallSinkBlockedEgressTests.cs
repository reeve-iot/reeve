using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginHttpCallSinkBlockedEgressTests
{
    private sealed class FakeRecorder : IBlockedEgressRecorder
    {
        public readonly List<BlockedEgressSignal> Signals = new();
        public void Record(BlockedEgressSignal signal) => Signals.Add(signal);
    }

    private static readonly Guid Inst = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void Ssrf_block_records_plugin_signal_with_type_and_instance()
    {
        var rec = new FakeRecorder();
        var sink = new PluginHttpCallSink(NullLogger.Instance, new OpenEgressAlerts(),
            pluginTypeId: "acme.thing", instanceId: Inst, blockedEgress: rec);

        sink.Record(new HttpCallRecord("GET", "169.254.169.254", "/latest", StatusCode: null,
            DurationMs: 1, Error: nameof(SsrfBlockedException)));

        var s = rec.Signals.Should().ContainSingle().Subject;
        s.Subsystem.Should().Be("plugin");
        s.Reason.Should().Be(nameof(SsrfBlockedException));
        s.Host.Should().Be("169.254.169.254");
        s.PluginTypeId.Should().Be("acme.thing");
        s.PluginInstanceId.Should().Be(Inst);
    }

    [Fact]
    public void Ssrf_block_records_structured_reason_ip_and_port_when_handler_supplies_them()
    {
        var rec = new FakeRecorder();
        var sink = new PluginHttpCallSink(NullLogger.Instance, new OpenEgressAlerts(),
            pluginTypeId: "acme.thing", instanceId: Inst, blockedEgress: rec);

        sink.Record(new HttpCallRecord("GET", "169.254.169.254", "/latest", StatusCode: null,
            DurationMs: 1, Error: nameof(SsrfBlockedException), BlockReason: nameof(SsrfBlockReason.BlockedPrivateIp),
            ResolvedIp: "169.254.169.254", BlockedPort: 80));

        var s = rec.Signals.Should().ContainSingle().Subject;
        s.Reason.Should().Be(nameof(SsrfBlockReason.BlockedPrivateIp));
        s.ResolvedIp.Should().Be("169.254.169.254");
        s.Port.Should().Be(80);
    }

    [Fact]
    public void Egress_denial_records_plugin_signal_with_host_not_allowlisted_reason()
    {
        var rec = new FakeRecorder();
        var sink = new PluginHttpCallSink(NullLogger.Instance, new OpenEgressAlerts(),
            pluginTypeId: "acme.thing", instanceId: Inst, blockedEgress: rec);

        sink.Record(new HttpCallRecord("GET", "evil.example.com", "/x", StatusCode: null,
            DurationMs: 1, Error: nameof(Reeve.PluginAbstractions.PluginEgressNotAllowedException)));

        var s = rec.Signals.Should().ContainSingle().Subject;
        s.Subsystem.Should().Be("plugin");
        s.Reason.Should().Be(PluginHttpCallSink.PluginHostNotAllowlistedReason);
        s.Host.Should().Be("evil.example.com");
        s.PluginInstanceId.Should().Be(Inst);
    }

    [Fact]
    public void A_refused_host_of_an_instance_keeps_its_fingerprint()
    {
        var rec = new FakeRecorder();
        var sink = new PluginHttpCallSink(NullLogger.Instance, new OpenEgressAlerts(),
            pluginTypeId: "acme.thing", instanceId: Inst, blockedEgress: rec);

        sink.Record(new HttpCallRecord("GET", "evil.example.com", "/x", null, 1,
            nameof(Reeve.PluginAbstractions.PluginEgressNotAllowedException), Port: 8443));

        var raised = EgressAlertFingerprint.TryCreate(rec.Signals.Should().ContainSingle().Subject)!;
        raised.Hash.Should().Be(EgressAlertFingerprint.TryCreate("plugin", Inst, "evil.example.com", 8443)!.Hash);
    }

    [Fact]
    public void A_refused_host_of_a_type_scope_is_recorded_with_its_type_and_no_instance()
    {
        var rec = new FakeRecorder();
        var sink = new PluginHttpCallSink(NullLogger.Instance, new OpenEgressAlerts(),
            pluginTypeId: "acme.thing", instanceId: null, blockedEgress: rec);

        sink.Record(new HttpCallRecord("GET", "evil.example.com", "/x", null, 1,
            nameof(Reeve.PluginAbstractions.PluginEgressNotAllowedException), Port: 8443));
        sink.Record(new HttpCallRecord("GET", "169.254.169.254", "/x", null, 1, nameof(SsrfBlockedException), BlockedPort: 80));

        rec.Signals.Should().HaveCount(2).And.OnlyContain(signal =>
            signal.Subsystem == "plugin" && signal.PluginTypeId == "acme.thing" && signal.PluginInstanceId == null);
    }

    [Fact]
    public void A_later_allowed_call_of_the_type_clears_its_alert_and_no_other()
    {
        var rec = new FakeRecorder();
        var open = new OpenEgressAlerts();
        var typeScope = new PluginHttpCallSink(NullLogger.Instance, open, "acme.thing", null, rec);
        var otherType = new PluginHttpCallSink(NullLogger.Instance, open, "acme.other", null, rec);
        var instance = new PluginHttpCallSink(NullLogger.Instance, open, "acme.thing", Inst, rec);
        typeScope.Record(new HttpCallRecord("GET", "api.example.com", "/x", null, 1,
            nameof(Reeve.PluginAbstractions.PluginEgressNotAllowedException), Port: 443));
        var denied = EgressAlertFingerprint.TryCreate(rec.Signals.Single())!;
        open.MarkOpen(denied);

        otherType.Record(new HttpCallRecord("GET", "api.example.com", "/x", 200, 1, null, Port: 443));
        instance.Record(new HttpCallRecord("GET", "api.example.com", "/x", 200, 1, null, Port: 443));
        open.Clears.TryRead(out _).Should().BeFalse("another type or an instance is another subject");

        typeScope.Record(new HttpCallRecord("GET", "api.example.com", "/x", 200, 1, null, Port: 443));
        open.Clears.TryRead(out var cleared).Should().BeTrue();
        cleared.Fingerprint.Should().Be(denied.Hash);
    }

    [Fact]
    public void Successful_call_records_nothing()
    {
        var rec = new FakeRecorder();
        var sink = new PluginHttpCallSink(NullLogger.Instance, new OpenEgressAlerts(),
            pluginTypeId: "acme.thing", instanceId: Inst, blockedEgress: rec);
        sink.Record(new HttpCallRecord("GET", "api.spotify.com", "/v1/me", 200, 12, null));
        rec.Signals.Should().BeEmpty();
    }

    [Fact]
    public void A_host_not_allowlisted_denial_carries_the_port_the_call_named()
    {
        var rec = new FakeRecorder();
        var sink = new PluginHttpCallSink(NullLogger.Instance, new OpenEgressAlerts(), pluginTypeId: "acme.thing", instanceId: Inst, blockedEgress: rec);

        sink.Record(new HttpCallRecord("GET", "evil.example.com", "/x", null, 1,
            nameof(Reeve.PluginAbstractions.PluginEgressNotAllowedException), Port: 8443));

        rec.Signals.Should().ContainSingle().Which.Port.Should().Be(8443);
    }

    [Fact]
    public void A_plugins_allowed_call_clears_its_own_denial_and_no_other_plugins()
    {
        var rec = new FakeRecorder();
        var open = new OpenEgressAlerts();
        var other = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var sink = new PluginHttpCallSink(NullLogger.Instance, open, "acme.thing", Inst, rec);
        var otherSink = new PluginHttpCallSink(NullLogger.Instance, open, "acme.thing", other, rec);
        sink.Record(new HttpCallRecord("GET", "api.example.com", "/x", null, 1,
            nameof(Reeve.PluginAbstractions.PluginEgressNotAllowedException), Port: 443));
        var denied = EgressAlertFingerprint.TryCreate(rec.Signals.Single())!;
        open.MarkOpen(denied);

        otherSink.Record(new HttpCallRecord("GET", "api.example.com", "/x", 200, 1, null, Port: 443));
        sink.Record(new HttpCallRecord("GET", "api.example.com", "/x", 200, 1, null, Port: 80));
        open.Clears.TryRead(out _).Should().BeFalse("another plugin or another port is another subject");

        sink.Record(new HttpCallRecord("GET", "API.example.com", "/x", 200, 1, null, Port: 443));
        open.Clears.TryRead(out var cleared).Should().BeTrue();
        cleared.Fingerprint.Should().Be(denied.Hash);
    }
}
