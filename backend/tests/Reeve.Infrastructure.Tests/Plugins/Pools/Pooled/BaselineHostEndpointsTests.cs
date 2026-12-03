using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class BaselineHostEndpointsTests
{
    private const string Source = "dev-1";

    private static readonly SwitchDevice Switch = new(Guid.Empty, Source, "Switch", true, null, [new SwitchChannel(0, true)]);

    [Fact]
    public async Task A_call_for_an_instance_bound_to_another_replica_is_refused()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind(PoolReplicaId.New());
        var unbound = rig.NewInstance();

        var otherReplica = () => rig.FromPoolAsync(
            BaselineTargets.DeviceEvent,
            new DeviceEventRequest(instance.InstanceId, DeviceEventRequest.Removed, Source),
            PoolPluginJson.Default.DeviceEventRequest);
        var unknown = () => rig.FromPoolAsync(
            BaselineTargets.DeviceEvent,
            new DeviceEventRequest(unbound.InstanceId, DeviceEventRequest.Removed, Source),
            PoolPluginJson.Default.DeviceEventRequest);

        (await otherReplica.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        (await unknown.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        instance.Events.ReceivedCalls().Should().BeEmpty();
        unbound.Events.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Log_entries_are_written_to_the_instances_logger_with_their_level()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        var entries = new[]
        {
            new LogEntry((int)LogLevel.Information, 7, "started", "plugin started", null),
            new LogEntry((int)LogLevel.Error, 0, null, "plugin failed", "System.InvalidOperationException: broken"),
        };

        await rig.FromPoolAsync(BaselineTargets.Log, new LogBatch(instance.InstanceId, entries, 0), PoolPluginJson.Default.LogBatch);

        instance.Logger.Entries.Should().Equal(
            new RecordingLogger.LoggedEntry(LogLevel.Information, new EventId(7, "started"), "plugin started"),
            new RecordingLogger.LoggedEntry(LogLevel.Error, new EventId(0, null), "plugin failed" + Environment.NewLine + "System.InvalidOperationException: broken"));
    }

    [Fact]
    public async Task A_dropped_count_is_logged_as_a_warning()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();

        await rig.FromPoolAsync(BaselineTargets.Log, new LogBatch(instance.InstanceId, [], 12), PoolPluginJson.Default.LogBatch);

        var entry = instance.Logger.Entries.Should().ContainSingle().Which;
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Message.Should().Contain("12");
    }

    [Fact]
    public async Task A_log_entry_longer_than_the_limit_is_cut_by_the_backend()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        var entry = new LogEntry(
            (int)LogLevel.Information,
            3,
            new string('n', LogWireLimits.MaxEventNameLength + 50),
            new string('m', LogWireLimits.MaxTextLength + 100),
            new string('e', LogWireLimits.MaxTextLength + 100));

        await rig.FromPoolAsync(BaselineTargets.Log, new LogBatch(instance.InstanceId, [entry], 0), PoolPluginJson.Default.LogBatch);

        var logged = instance.Logger.Entries.Should().ContainSingle().Which;
        logged.Message.Should().Be(new string('m', LogWireLimits.MaxTextLength) + Environment.NewLine + new string('e', LogWireLimits.MaxTextLength));
        logged.EventId.Name.Should().Be(new string('n', LogWireLimits.MaxEventNameLength));
    }

    [Fact]
    public async Task A_log_entry_with_an_undefined_level_is_refused()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        var entries = new[]
        {
            new LogEntry((int)LogLevel.Information, 1, null, "fine", null),
            new LogEntry(42, 2, null, "undefined level", null),
        };

        var send = () => rig.FromPoolAsync(BaselineTargets.Log, new LogBatch(instance.InstanceId, entries, 0), PoolPluginJson.Default.LogBatch);

        (await send.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedRequest);
        instance.Logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task A_canonical_state_reaches_the_sink_as_its_own_subtype_with_reported_keys()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        var state = Switch with { ReportedKeys = new HashSet<string> { "channels" } };

        await rig.FromPoolAsync(
            BaselineTargets.DeviceEvent,
            new DeviceEventRequest(instance.InstanceId, DeviceEventRequest.State, Source) { CanonicalState = PoolCanonicalStates.ToWire(state), RawPayload = "{\"raw\":1}" },
            PoolPluginJson.Default.DeviceEventRequest);

        await instance.Events.Received(1).DeviceStateChangedAsync(
            Source,
            Arg.Is<CanonicalDevice>(received => received is SwitchDevice && received.ReportedKeys != null && received.ReportedKeys.SetEquals(new[] { "channels" })),
            "{\"raw\":1}",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_canonical_state_that_cannot_be_read_is_refused_as_value_not_carried()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        using var misfit = JsonDocument.Parse("\"not a switch\"");

        var send = () => rig.FromPoolAsync(
            BaselineTargets.DeviceEvent,
            new DeviceEventRequest(instance.InstanceId, DeviceEventRequest.State, Source)
            {
                CanonicalState = new PoolCanonicalState(DeviceType.Switch, misfit.RootElement, null),
            },
            PoolPluginJson.Default.DeviceEventRequest);

        var failure = await send.Should().ThrowAsync<PoolCallException>();
        failure.Which.Code.Should().Be(PluginCallCodes.ValueNotCarried);
        failure.Which.Message.Should().Contain("Switch");
        instance.Events.ReceivedCalls().Should().BeEmpty();
        await rig.FromPoolAsync(
            BaselineTargets.DeviceEvent,
            new DeviceEventRequest(instance.InstanceId, DeviceEventRequest.Availability, Source) { Online = true },
            PoolPluginJson.Default.DeviceEventRequest);
        await instance.Events.Received(1).DeviceAvailabilityChangedAsync(Source, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Every_device_event_kind_reaches_its_sink_member()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("emit", "discover,raw-state,state,capabilities,availability,event,remove"));

        await instance.Plugin.StartAsync(CancellationToken.None);

        await instance.Events.Received(1).DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(device => device.SourceId == "fixture-1"), Arg.Any<CancellationToken>());
        await instance.Events.Received(1).DeviceStateChangedAsync("fixture-1", "{\"on\":true}", Arg.Any<CancellationToken>());
        await instance.Events.Received(1).DeviceStateChangedAsync("fixture-1", Arg.Is<CanonicalDevice>(state => state is SwitchDevice), null, Arg.Any<CancellationToken>());
        await instance.Events.Received(1).DeviceCapabilitiesChangedAsync("fixture-1", Arg.Is<CapabilityAvailabilityDescriptor>(descriptor => descriptor.DeviceType == DeviceType.Switch), Arg.Any<CancellationToken>());
        await instance.Events.Received(1).DeviceAvailabilityChangedAsync("fixture-1", true, Arg.Any<CancellationToken>());
        await instance.Events.Received(1).DeviceEventOccurredAsync("fixture-1", Arg.Is<DeviceEventOccurredEvent>(occurred => occurred.EventType == "button"), null, null, Arg.Any<CancellationToken>());
        await instance.Events.Received(1).DeviceRemovedAsync("fixture-1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_issue_is_raised_as_a_report_with_subject_docs_url_and_clr_metadata()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        IssueReport? raised = null;
        instance.Issues.RaiseIssueAsync(Arg.Do<IssueReport>(report => raised = report), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        using var intent = JsonDocument.Parse("{\"intentId\":\"abc\",\"attempts\":3,\"ratio\":0.5,\"flag\":true,\"none\":null}");
        var metadata = intent.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());

        await rig.FromPoolAsync(
            BaselineTargets.RaiseIssue,
            new RaiseIssueRequest(instance.InstanceId, "code", IssueSeverity.Error, "message", "hint", "flow", metadata, "device-1", "https://example.org/docs"),
            PoolPluginJson.Default.RaiseIssueRequest);

        raised.Should().NotBeNull();
        raised!.Code.Should().Be("code");
        raised.Severity.Should().Be(IssueSeverity.Error);
        raised.Message.Should().Be("message");
        raised.FixHint.Should().Be("hint");
        raised.RepairFlowId.Should().Be("flow");
        raised.Subject.Should().Be("device-1");
        raised.DocsUrl.Should().Be("https://example.org/docs");
        raised.Metadata!["intentId"].Should().BeOfType<string>().Which.Should().Be("abc");
        raised.Metadata["attempts"].Should().BeOfType<long>().Which.Should().Be(3);
        raised.Metadata["ratio"].Should().BeOfType<double>().Which.Should().Be(0.5);
        raised.Metadata["flag"].Should().Be(true);
        raised.Metadata["none"].Should().BeNull();
    }

    [Fact]
    public async Task An_issue_clear_names_its_code_and_subject()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();

        await rig.FromPoolAsync(BaselineTargets.ClearIssue, new ClearIssueRequest(instance.InstanceId, "code", "device-1"), PoolPluginJson.Default.ClearIssueRequest);

        await instance.Issues.Received(1).ClearIssueAsync("code", "device-1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_facade_that_throws_fails_the_plugins_call_and_keeps_the_session()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        await instance.Plugin.StartAsync(CancellationToken.None);
        var input = instance.Plugin.TryGetCapability<IInputPlugin>()!;
        instance.Events.DeviceStateChangedAsync(Source, "{}", Arg.Any<CancellationToken>()).Throws(new IOException("boom"));

        var direct = () => rig.FromPoolAsync(
            BaselineTargets.DeviceEvent,
            new DeviceEventRequest(instance.InstanceId, DeviceEventRequest.RawState, Source) { StateJson = "{}" },
            PoolPluginJson.Default.DeviceEventRequest);
        var viaPlugin = () => input.SendDeviceCommandAsync(Source, "echo", "{}", CancellationToken.None);

        var refused = await direct.Should().ThrowAsync<PoolCallException>();
        refused.Which.Code.Should().Be(HostFaultCodes.HostFailed);
        refused.Which.Message.Should().Be("IOException: boom");
        var failed = await viaPlugin.Should().ThrowAsync<PooledPluginCallException>();
        failed.Which.Code.Should().Be(PluginCallCodes.PluginFailed);
        failed.Which.Message.Should().Contain("boom");
        await input.SendDeviceCommandAsync(Source, "echo", "{\"on\":true}", CancellationToken.None);
        await instance.Events.Received(1).DeviceStateChangedAsync(Source, "{\"on\":true}", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Audit_metadata_arrives_as_json()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance(("emit", "audit-object"));
        object? metadata = null;
        instance.Audit.WriteAsync(
            "fixture.audit",
            "fixture",
            null,
            null,
            Arg.Do<object?>(value => metadata = value),
            Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        await instance.Plugin.StartAsync(CancellationToken.None);

        var json = metadata.Should().BeOfType<JsonElement>().Subject;
        json.GetProperty("reason").GetString().Should().Be("x");
        json.GetProperty("count").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task An_audit_entry_without_metadata_arrives_without_metadata()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        var entityId = Guid.NewGuid();
        var actorId = Guid.NewGuid();

        await rig.FromPoolAsync(
            BaselineTargets.Audit,
            new AuditRequest(instance.InstanceId, "action", "entity", entityId, actorId, null),
            PoolPluginJson.Default.AuditRequest);

        await instance.Audit.Received(1).WriteAsync("action", "entity", entityId, actorId, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Protect_and_unprotect_go_through_the_instances_protector()
    {
        await using var rig = await PooledRig.StartAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        instance.Protector.Protect(Arg.Any<byte[]>()).Returns(call => call.Arg<byte[]>().Reverse().ToArray());
        instance.Protector.Unprotect(Arg.Any<byte[]>()).Returns(call => call.Arg<byte[]>().Select(value => (byte)(value + 1)).ToArray());

        var protectedData = await rig.FromPoolAsync(BaselineTargets.Protect, new ProtectRequest(instance.InstanceId, [1, 2, 3]), PoolPluginJson.Default.ProtectRequest, PoolPluginJson.Default.ProtectResponse);
        var plain = await rig.FromPoolAsync(BaselineTargets.Unprotect, new ProtectRequest(instance.InstanceId, [1, 2, 3]), PoolPluginJson.Default.ProtectRequest, PoolPluginJson.Default.ProtectResponse);

        protectedData.Data.Should().Equal(3, 2, 1);
        plain.Data.Should().Equal(2, 3, 4);
    }
}
