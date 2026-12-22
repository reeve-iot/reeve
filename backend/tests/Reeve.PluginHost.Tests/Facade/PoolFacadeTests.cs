using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolFacadeTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_host_call_of_an_instance_arrives_with_its_lane_and_owner()
    {
        var id = Guid.NewGuid();
        var bindingId = Guid.NewGuid();
        var caller = new CapturingCaller();
        await using var services = TestIdentity.Services(new CreateInstanceRequest(id, bindingId, new Dictionary<string, string>(), new ScopeGrant("type", "path", "sha", "replica", [], true, [], 0, [], null, 10_000, null)), caller, TimeProvider.System, NullLoggerFactory.Instance);

        await services.AuditSink.WriteAsync("action", "entity");

        caller.Options.Should().ContainSingle().Which.Should().Be(new PoolCallOptions(PoolDeadlines.Call, PoolOwners.Lane(bindingId), PoolOwners.Instance(id), PoolCallClass.Normal, new PoolRoute.Binding(bindingId)));
    }

    [Fact]
    public async Task A_state_feed_of_host_services_that_are_not_an_instance_s_refuses_to_subscribe_without_a_call()
    {
        var caller = new CapturingCaller();
        var grant = TestIdentity.GrantOf([HostFacades.DevicesRead]);
        await using var services = new PoolHostServices(TestIdentity.OfType("Vendor.Thing"), grant, caller, NoHostReplicas.Instance, TimeProvider.System, NullLoggerFactory.Instance);
        var read = services.TryGet<IDeviceReadAccess>()!;

        var state = () => read.StateFeed.Subscribe((_, _) => Task.CompletedTask);
        var typed = () => read.TypedStateFeed.Subscribe((_, _) => Task.CompletedTask);

        state.Should().Throw<NotSupportedException>().WithMessage("A state feed belongs to a plugin instance.");
        typed.Should().Throw<NotSupportedException>().WithMessage("A state feed belongs to a plugin instance.");
        caller.Options.Should().BeEmpty();
    }

    [Fact]
    public async Task A_blocking_protect_call_carries_the_owner_and_no_lane_and_is_urgent()
    {
        var id = Guid.NewGuid();
        var bindingId = Guid.NewGuid();
        var caller = new CapturingCaller();
        await using var services = TestIdentity.Services(new CreateInstanceRequest(id, bindingId, new Dictionary<string, string>(), new ScopeGrant("type", "path", "sha", "replica", [], true, [], 0, [], null, 10_000, null)), caller, TimeProvider.System, NullLoggerFactory.Instance);

        services.DataProtector.Protect([1, 2]);

        caller.Options.Should().ContainSingle().Which.Should().Be(new PoolCallOptions(PoolDeadlines.Call, null, PoolOwners.Instance(id), Class: PoolCallClass.Urgent, Route: new PoolRoute.Binding(bindingId)));
    }

    [Fact]
    public async Task Each_device_event_kind_reaches_the_backend_with_its_values()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("emit", "discover,state,raw-state,capabilities,availability,event,remove")));

        await rig.StartInstanceAsync(id);
        await rig.WaitForAsync<DeviceEventRequest>(7);

        var events = rig.Recorded<DeviceEventRequest>();
        events.Select(@event => @event.Kind).Should().Equal(
            DeviceEventRequest.Discovered,
            DeviceEventRequest.State,
            DeviceEventRequest.RawState,
            DeviceEventRequest.Capabilities,
            DeviceEventRequest.Availability,
            DeviceEventRequest.Occurred,
            DeviceEventRequest.Removed);
        events.Should().OnlyContain(@event => @event.InstanceId == id && @event.DeviceSourceId == "fixture-1");
        events[0].Device.Should().BeOfType<DiscoveredUnknownDevice>().Which.SourceId.Should().Be("fixture-1");
        var state = PoolCanonicalStates.FromWire(events[1].CanonicalState!).Should().BeOfType<SwitchDevice>().Subject;
        state.Channels.Single().IsOn.Should().BeTrue();
        events[2].StateJson.Should().Be("{\"on\":true}");
        events[3].Descriptor!.Capabilities.Single().Key.Should().Be("power");
        events[4].Online.Should().BeTrue();
        events[5].Event!.EventType.Should().Be("button");
    }

    [Fact]
    public async Task A_burst_of_unawaited_device_events_arrives_complete_and_in_order()
    {
        await using var rig = await PoolRig.StartAsync();
        var hold = rig.HoldDeviceEvents();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("emit", "burst:500")));
        var start = rig.StartInstanceAsync(id);

        await hold.Entered.WaitAsync(HangGuard);
        hold.Release();
        await start.WaitAsync(HangGuard);
        await rig.WaitForLogAsync("burst ok");

        var numbers = rig.Recorded<DeviceEventRequest>().Select(@event => JsonElement.Parse(@event.StateJson!).GetProperty("n").GetInt32()).ToList();
        numbers.Should().Equal(Enumerable.Range(1, 500));
    }

    [Fact]
    public async Task A_device_event_larger_than_a_frame_fails_that_call_and_keeps_the_session()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("emit", "huge-state,raw-state")));

        await rig.StartInstanceAsync(id);
        await rig.WaitForLogAsync("huge-state failed with ArgumentException");
        var health = await rig.HealthAsync(id);

        rig.Recorded<DeviceEventRequest>().Should().ContainSingle().Which.StateJson.Should().Be("{\"on\":true}");
        health.Status.Should().Be(PluginHealthStatus.Healthy);
    }

    [Fact]
    public async Task Audit_metadata_of_an_anonymous_object_arrives_as_its_json()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("emit", "audit-object")));

        await rig.StartInstanceAsync(id);
        await rig.WaitForAsync<AuditRequest>(1);

        var audit = rig.Recorded<AuditRequest>().Single();
        audit.Action.Should().Be("fixture.audit");
        audit.EntityType.Should().Be("fixture");
        audit.Metadata!.Value.GetRawText().Should().Be("{\"reason\":\"x\",\"count\":2}");
    }

    [Fact]
    public async Task An_issue_report_arrives_with_subject_and_docs_url()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("emit", "issue-report")));

        await rig.StartInstanceAsync(id);
        await rig.WaitForAsync<RaiseIssueRequest>(1);

        var raised = rig.Recorded<RaiseIssueRequest>().Single();
        raised.Code.Should().Be("fixture-issue");
        raised.Severity.Should().Be(IssueSeverity.Error);
        raised.Subject.Should().Be("device-1");
        raised.DocsUrl.Should().Be("https://example.org/docs");
    }

    [Fact]
    public async Task Clearing_an_issue_carries_the_subject()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("emit", "clear-issue-subject")));

        await rig.StartInstanceAsync(id);
        await rig.WaitForAsync<ClearIssueRequest>(1);

        rig.Recorded<ClearIssueRequest>().Single().Should().Be(new ClearIssueRequest(id, "fixture-issue", "device-1"));
    }

    [Fact]
    public async Task Protect_and_unprotect_round_trip_through_the_backend()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        await rig.CreateAsync(rig.CreateRequest(id, null, ("emit", "protect")));

        await rig.StartInstanceAsync(id);
        await rig.WaitForLogAsync("protect round trip ok");

        rig.Recorded<ProtectRequest>().Select(request => request.Data).Should().SatisfyRespectively(
            first => first.Should().Equal(1, 2, 3),
            second => second.Should().Equal(3, 2, 1));
    }

    [Fact]
    public async Task Granted_scopes_are_those_of_the_create_request()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var request = rig.CreateRequest(id, null, ("emit", "scopes")).With(grant => grant with { AllDeviceTypesGranted = false, GrantedDeviceTypes = ["Switch"] });
        await rig.CreateAsync(request);

        await rig.StartInstanceAsync(id);

        await rig.WaitForLogAsync("scopes Switch=True Light=False");
    }

    [Fact]
    public async Task TryGet_answers_null_for_a_gated_facade()
    {
        await using var rig = await PoolRig.StartAsync();
        await using var services = TestIdentity.Services(rig.CreateRequest(Guid.NewGuid()), rig.Caller, rig.HostTime, rig.Logs);
        IPluginHostServices facade = services;

        facade.TryGet<IDeviceEventSink>().Should().BeNull();
        facade.Has<IDeviceEventSink>().Should().BeFalse();
    }

    [Fact]
    public async Task After_dispose_a_lookup_answers_the_stub_it_had_created_and_null_for_the_rest_without_creating_or_throwing()
    {
        var created = new List<string>();
        var facades = TestIdentity.Facades(
            new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("type", "path", "sha", "replica", [], true, [], 0, [HostFacades.Cache, HostFacades.Settings], null, 10_000, null)),
            new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), new CapturingCaller()),
            TimeProvider.System,
            NullLogger.Instance);
        facades.Add(HostFacades.Cache, () =>
        {
            created.Add("cache");
            return new CacheStub();
        });
        facades.Add(HostFacades.Settings, () =>
        {
            created.Add("settings");
            return new SettingsStub();
        });
        var stub = facades.TryGet<CacheStub>();
        await facades.DisposeAsync(new TeardownClock(PoolDeadlines.Teardown, TimeProvider.System));

        var afterwards = () => (facades.TryGet<CacheStub>(), facades.TryGet<SettingsStub>(), facades.TryGet<string>());

        var answers = afterwards.Should().NotThrow().Subject;
        answers.Item1.Should().BeSameAs(stub);
        answers.Item2.Should().BeNull();
        answers.Item3.Should().BeNull();
        created.Should().Equal("cache");
    }

    [Fact]
    public async Task Calls_to_the_backend_carry_the_bindings_lane()
    {
        await using var rig = await PoolRig.StartAsync();
        var id = Guid.NewGuid();
        var request = rig.CreateRequest(id, null, ("emit", "raw-state"));
        await rig.CreateAsync(request);

        await rig.StartInstanceAsync(id);
        await rig.WaitForAsync<DeviceEventRequest>(1);

        rig.Lanes.Should().NotBeEmpty().And.OnlyContain(lane => lane == PoolOwners.Lane(request.BindingId));
    }

    [Fact]
    public async Task A_state_that_cannot_be_carried_faults_the_returned_task_instead_of_throwing()
    {
        await using var rig = await PoolRig.StartAsync();
        var sink = new PoolDeviceEventSink(Guid.NewGuid(), new PendingDeviceReports(new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), rig.Caller), TimeProvider.System, NullLogger.Instance));
        Task? send = null;

        var call = () =>
        {
            send = sink.DeviceStateChangedAsync("source-1", new MismatchedDevice(), null, CancellationToken.None);
        };

        call.Should().NotThrow();
        await Assert.ThrowsAsync<ArgumentException>(() => send!);
    }

    [Fact]
    public async Task A_state_with_a_null_in_a_required_member_is_refused_as_a_value_that_is_not_carried_without_the_value()
    {
        await using var rig = await PoolRig.StartAsync();
        var sink = new PoolDeviceEventSink(Guid.NewGuid(), new PendingDeviceReports(new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), rig.Caller), TimeProvider.System, NullLogger.Instance));
        var state = new SwitchDevice(Guid.NewGuid(), "recognisable-source", null!, true, null, []);

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => sink.DeviceStateChangedAsync("source-1", state, null, CancellationToken.None));

        failure.Message.Should().Contain("SwitchDevice").And.Contain("friendlyName").And.NotContain("recognisable-source");
    }

    [Fact]
    public async Task Issue_metadata_that_cannot_be_carried_faults_the_returned_task_with_the_plugins_exception_and_sends_nothing()
    {
        var caller = new CapturingCaller();
        var registry = new PoolIssueRegistry(Guid.NewGuid(), new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), caller));
        var cycle = new Cycle();
        cycle.Next = cycle;
        var metadata = new Dictionary<string, object?> { ["cycle"] = cycle };
        var report = new IssueReport { Code = "c", Severity = IssueSeverity.Warning, Message = "m", Metadata = metadata };
        Task? raised = null;
        Task? reported = null;

        var call = () =>
        {
            raised = registry.RaiseIssueAsync("c", IssueSeverity.Warning, "m", metadata: metadata);
            reported = registry.RaiseIssueAsync(report, CancellationToken.None);
        };

        call.Should().NotThrow();
        await Assert.ThrowsAsync<ArgumentException>(() => raised!);
        await Assert.ThrowsAsync<ArgumentException>(() => reported!);
        caller.Options.Should().BeEmpty();
    }

    [Fact]
    public async Task Audit_metadata_that_cannot_be_carried_faults_the_returned_task_with_the_plugins_exception_and_sends_nothing()
    {
        var caller = new CapturingCaller();
        var sink = new PoolAuditSink(Guid.NewGuid(), new HostCalls(TestIdentity.Of(Guid.NewGuid(), Guid.NewGuid()), caller));
        var cycle = new Cycle();
        cycle.Next = cycle;
        Task? written = null;

        var call = () =>
        {
            written = sink.WriteAsync("action", "entity", metadata: cycle);
        };

        call.Should().NotThrow();
        await Assert.ThrowsAsync<ArgumentException>(() => written!);
        caller.Options.Should().BeEmpty();
    }

    private sealed class CacheStub;

    private sealed class SettingsStub;

    private sealed record MismatchedDevice() : CanonicalDevice(Guid.Empty, "source-1", "Mismatched", DeviceType.Switch, true, null);

    private sealed class Cycle
    {
        public Cycle? Next { get; set; }
    }

    private sealed class CapturingCaller : IPoolCaller
    {
        public List<PoolCallOptions> Options { get; } = [];

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TRequest> requestInfo,
            System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            Options.Add(options);
            return Task.FromResult(typeof(TResponse) == typeof(ProtectResponse) ? (TResponse)(object)new ProtectResponse([]) : (TResponse)(object)new PoolEmpty());
        }
    }
}
