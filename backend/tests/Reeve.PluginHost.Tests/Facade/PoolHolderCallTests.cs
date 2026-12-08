using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Protocol.Tests;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class PoolHolderCallTests
{
    private const string Resource = "bridge-1";
    private const string Source = "dev-1";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static readonly DeviceCommand Command = DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.on", true));

    public enum Member
    {
        Typed,
        Raw,
        Resync,
    }

    public static TheoryData<Member> Members => new(Member.Typed, Member.Raw, Member.Resync);

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_holder_call_inside_a_forwarded_call_is_refused_already_forwarded_without_a_host_call(Member member)
    {
        await using var rig = await Rig.OwningAsync();

        var refused = await Record.ExceptionAsync(() => PoolForwardedCall.RunAsync(() => rig.Call(member, Resource)));
        var unowned = await Record.ExceptionAsync(() => PoolForwardedCall.RunAsync(() => rig.Call(member, "other-resource")));

        foreach (var failure in new[] { refused, unowned })
        {
            var unavailable = failure.Should().BeOfType<PluginHolderUnavailableException>().Subject;
            unavailable.Reason.Should().Be(PluginHolderUnavailableReason.AlreadyForwarded);
        }

        ((PluginHolderUnavailableException)refused!).ResourceId.Should().Be(Resource);
        ((PluginHolderUnavailableException)unowned!).ResourceId.Should().Be("other-resource");
        rig.Plugin.Runs.Should().BeEmpty();
        rig.HolderCalls.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_call_for_a_resource_the_instance_owns_runs_in_the_plugin_and_its_exception_comes_back_unchanged(Member member)
    {
        await using var rig = await Rig.OwningAsync();

        await rig.Call(member, Resource);
        var refusal = new InvalidOperationException("the plugin refused");
        rig.Plugin.Throws = refusal;
        var failure = await Record.ExceptionAsync(() => rig.Call(member, Resource));

        rig.Plugin.Runs.Should().Equal(member, member);
        rig.Plugin.Arguments.Should().OnlyContain(arguments => arguments == ExpectedArguments(member));
        failure.Should().BeSameAs(refusal);
        rig.HolderCalls.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_call_the_plugin_runs_for_itself_carries_the_mark(Member member)
    {
        await using var rig = await Rig.OwningAsync();
        Exception? inner = null;
        bool? marked = null;
        rig.Plugin.During = async () =>
        {
            marked = PoolForwardedCall.IsRunning;
            inner = await Record.ExceptionAsync(() => rig.Call(Member.Resync, Resource));
        };

        await rig.Call(member, Resource);

        marked.Should().BeTrue();
        inner.Should().BeOfType<PluginHolderUnavailableException>().Which.Reason.Should().Be(PluginHolderUnavailableReason.AlreadyForwarded);
        rig.HolderCalls.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_call_for_a_resource_it_does_not_own_goes_to_the_host(Member member)
    {
        await using var rig = await Rig.OwningAsync();

        await rig.Call(member, "peer-resource");

        var call = rig.HolderCalls.Should().ContainSingle().Subject;
        call.Target.Should().Be(member switch
        {
            Member.Typed => LeaseTargets.HolderTypedCommand,
            Member.Raw => LeaseTargets.HolderCommand,
            _ => LeaseTargets.HolderResync,
        });
        switch (member)
        {
            case Member.Typed:
                call.Request.Should().BeOfType<HolderTypedCommandRequest>().Which.Should().BeEquivalentTo(
                    new HolderTypedCommandRequest(rig.InstanceId, "peer-resource", Source, Command));
                break;
            case Member.Raw:
                call.Request.Should().Be(new HolderRawCommandRequest(rig.InstanceId, "peer-resource", Source, "toggle", "{}"));
                break;
            default:
                call.Request.Should().Be(new HolderResyncRequest(rig.InstanceId, "peer-resource"));
                break;
        }

        (call.Options with { Binding = null }).Should().Be(new PoolCallOptions(PoolLeaseLimits.HolderCallDeadline, null, PoolOwners.Instance(rig.InstanceId)));
        call.Options.Class.Should().Be(PoolCallClass.Normal);
        rig.Plugin.Runs.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_holder_call_a_lease_call_and_a_facade_call_travel_under_the_instance_as_their_one_owner(Member member)
    {
        await using var rig = await Rig.OwningAsync();
        rig.Caller.Script(LeaseTargets.Check, _ => new LeaseCheckResponse([new LeaseValidity("lease-1", 27_000)]));
        await rig.Call(member, "peer-resource");
        rig.Time.Advance(PoolDeadlines.LeaseCheckInterval);
        await rig.Caller.WaitForCallAsync(LeaseTargets.Check, 1).WaitAsync(Guard);
        var second = (await rig.Ownership.TryAcquireAsync("second-resource"))!;
        await second.DisposeAsync();

        var instance = PoolOwners.Instance(rig.InstanceId);
        var acquire = rig.Caller.CallsTo(LeaseTargets.Acquire).First().Options;
        var check = rig.Caller.CallsTo(LeaseTargets.Check).First().Options;
        var release = rig.Caller.CallsTo(LeaseTargets.Release).Should().NotBeEmpty().And.Subject.First().Options;
        var holder = rig.HolderCalls.Should().ContainSingle().Subject.Options;
        new[] { acquire.Owner, release.Owner, check.Owner, holder.Owner }.Should().OnlyContain(owner => owner == instance);
        check.Class.Should().Be(PoolCallClass.Reserved);
        new[] { acquire.Class, release.Class, holder.Class }.Should().OnlyContain(callClass => callClass == PoolCallClass.Normal);
    }

    [Fact]
    public async Task Sixteen_holder_calls_in_flight_do_not_delay_the_lease_check()
    {
        await using var pair = new SessionPair();
        var entered = 0;
        var sixteen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.B.Handle(
            LeaseTargets.HolderResync,
            PoolLeaseJson.Default.HolderResyncRequest,
            PoolProtocolJson.Default.PoolEmpty,
            async (_, _, _) =>
            {
                if (Interlocked.Increment(ref entered) == PoolCallLimits.MaxOutstandingPerOwner)
                {
                    sixteen.TrySetResult();
                }

                await release.Task;
                return new PoolEmpty();
            });
        pair.B.Handle(
            LeaseTargets.Check,
            PoolLeaseJson.Default.LeaseCheckRequest,
            PoolLeaseJson.Default.LeaseCheckResponse,
            (_, _, _) => Task.FromResult(new LeaseCheckResponse([])));
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var instanceId = Guid.NewGuid();
        var calls = new HostCalls(TestIdentity.Of(instanceId, Guid.NewGuid()), caller);
        await using var ownership = new PoolConnectionOwnership(instanceId, calls, new FakeTimeProvider(), new RecordingLoggerFactory().CreateLogger("ownership"));
        var holderCalls = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner)
            .Select(_ => ownership.TriggerResyncOnHolderAsync("peer-resource", CancellationToken.None))
            .ToList();

        try
        {
            await sixteen.Task.WaitAsync(Guard);

            var check = await calls.CallAsync(
                LeaseTargets.Check,
                new LeaseCheckRequest(instanceId, ["lease-1"]),
                PoolLeaseJson.Default.LeaseCheckRequest,
                PoolLeaseJson.Default.LeaseCheckResponse,
                CancellationToken.None,
                PoolDeadlines.LeaseCheck,
                PoolCallClass.Reserved).WaitAsync(Guard);

            check.Held.Should().BeEmpty();
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(holderCalls).WaitAsync(Guard);
        }
    }

    [Fact]
    public async Task Sixteen_facade_calls_in_flight_do_not_delay_the_lease_check()
    {
        await using var pair = new SessionPair();
        var entered = 0;
        var sixteen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pair.B.Handle(
            LeaseTargets.HolderResync,
            PoolLeaseJson.Default.HolderResyncRequest,
            PoolProtocolJson.Default.PoolEmpty,
            async (_, _, _) =>
            {
                if (Interlocked.Increment(ref entered) == PoolCallLimits.MaxOutstandingPerOwner)
                {
                    sixteen.TrySetResult();
                }

                await release.Task;
                return new PoolEmpty();
            });
        pair.B.Handle(
            LeaseTargets.Check,
            PoolLeaseJson.Default.LeaseCheckRequest,
            PoolLeaseJson.Default.LeaseCheckResponse,
            (_, _, _) => Task.FromResult(new LeaseCheckResponse([])));
        await pair.StartAsync();
        using var caller = new GatedPoolCaller(pair.A, pair.TimeA);
        var instanceId = Guid.NewGuid();
        var calls = new HostCalls(TestIdentity.Of(instanceId, Guid.NewGuid()), caller);
        var facadeCalls = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner)
            .Select(_ => calls.CallAsync(
                LeaseTargets.HolderResync,
                new HolderResyncRequest(instanceId, "peer-resource"),
                PoolLeaseJson.Default.HolderResyncRequest,
                PoolProtocolJson.Default.PoolEmpty,
                CancellationToken.None))
            .ToList();

        try
        {
            await sixteen.Task.WaitAsync(Guard);

            var check = await calls.CallAsync(
                LeaseTargets.Check,
                new LeaseCheckRequest(instanceId, ["lease-1"]),
                PoolLeaseJson.Default.LeaseCheckRequest,
                PoolLeaseJson.Default.LeaseCheckResponse,
                CancellationToken.None,
                PoolDeadlines.LeaseCheck,
                PoolCallClass.Reserved).WaitAsync(Guard);

            check.Held.Should().BeEmpty();
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(facadeCalls).WaitAsync(Guard);
        }
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_lease_that_is_lost_no_longer_runs_the_call_in_the_pool(Member member)
    {
        await using var rig = await Rig.OwningAsync();
        rig.Time.Advance(TimeSpan.FromMilliseconds(27_001));

        await rig.Call(member, Resource);

        rig.Plugin.Runs.Should().BeEmpty();
        rig.HolderCalls.Should().ContainSingle();
    }

    [Theory]
    [InlineData(LeaseFaultCodes.HolderUnavailable, LeaseFaultData.Reason, "NoHolder")]
    [InlineData(LeaseFaultCodes.HolderUnavailable, LeaseFaultData.Reason, "NotTaken")]
    [InlineData(LeaseFaultCodes.HolderUnavailable, LeaseFaultData.Reason, "HolderMoved")]
    [InlineData(LeaseFaultCodes.HolderUnavailable, LeaseFaultData.Reason, "AlreadyForwarded")]
    [InlineData(LeaseFaultCodes.HolderUnconfirmed, null, null)]
    [InlineData(LeaseFaultCodes.HolderFailed, LeaseFaultData.ReasonCode, "timeout")]
    [InlineData(LeaseFaultCodes.HolderFailed, LeaseFaultData.ReasonCode, "forwarded-again")]
    public async Task Each_holder_failure_becomes_its_SDK_exception_with_the_resource_id(string code, string? dataKey, string? dataValue)
    {
        await using var rig = await Rig.OwningAsync();
        var data = dataKey is null ? null : new Dictionary<string, string> { [dataKey] = dataValue! };
        rig.Caller.Script(LeaseTargets.HolderResync, _ => throw new PoolCallException(code, "the holder said no", data));

        var failure = await Record.ExceptionAsync(() => rig.Ownership.TriggerResyncOnHolderAsync("peer-resource", CancellationToken.None));

        switch (code)
        {
            case LeaseFaultCodes.HolderUnavailable:
                var unavailable = failure.Should().BeOfType<PluginHolderUnavailableException>().Subject;
                unavailable.ResourceId.Should().Be("peer-resource");
                unavailable.Reason.ToString().Should().Be(dataValue);
                break;
            case LeaseFaultCodes.HolderUnconfirmed:
                failure.Should().BeOfType<PluginHolderCallUnconfirmedException>().Which.ResourceId.Should().Be("peer-resource");
                break;
            default:
                var failed = failure.Should().BeOfType<PluginHolderCallFailedException>().Subject;
                failed.ResourceId.Should().Be("peer-resource");
                failed.ReasonCode.Should().Be(dataValue);
                break;
        }
    }

    [Theory]
    [InlineData("Teleported")]
    [InlineData("2")]
    public async Task A_holder_unavailable_with_a_reason_that_is_not_a_member_comes_back_as_it_is(string reason)
    {
        await using var rig = await Rig.OwningAsync();
        rig.Caller.Script(
            LeaseTargets.HolderResync,
            _ => throw new PoolCallException(LeaseFaultCodes.HolderUnavailable, "newer reason", new Dictionary<string, string> { [LeaseFaultData.Reason] = reason }));

        var failure = await Record.ExceptionAsync(() => rig.Ownership.TriggerResyncOnHolderAsync("peer-resource", CancellationToken.None));

        failure.Should().BeOfType<HostCallFailedException>().Which.Code.Should().Be(LeaseFaultCodes.HolderUnavailable);
    }

    [Fact]
    public async Task Any_other_failure_of_the_host_call_comes_back_as_it_is()
    {
        await using var rig = await Rig.OwningAsync();
        rig.Caller.Script(LeaseTargets.HolderResync, _ => throw new PoolCallException(HostFaultCodes.ArgumentInvalid, "bad value"));

        var failure = await Record.ExceptionAsync(() => rig.Ownership.TriggerResyncOnHolderAsync("peer-resource", CancellationToken.None));

        failure.Should().BeOfType<ArgumentException>().Which.Message.Should().Be("bad value");
    }

    [Fact]
    public async Task A_deadline_is_an_unconfirmed_call()
    {
        await using var rig = await Rig.OwningAsync();
        rig.Caller.Script(LeaseTargets.HolderResync, _ => throw new PoolCallException(PoolCallCodes.DeadlineExceeded, "The call exceeded its deadline."));

        var failure = await Record.ExceptionAsync(() => rig.Ownership.TriggerResyncOnHolderAsync("peer-resource", CancellationToken.None));

        failure.Should().BeOfType<PluginHolderCallUnconfirmedException>().Which.ResourceId.Should().Be("peer-resource");
    }

    [Fact]
    public async Task A_cancelled_call_is_cancelled_and_not_an_unconfirmed_call()
    {
        await using var rig = await Rig.OwningAsync();
        using var cancellation = new CancellationTokenSource();
        rig.Caller.Script(LeaseTargets.HolderResync, _ => null);
        var call = rig.Ownership.TriggerResyncOnHolderAsync("peer-resource", cancellation.Token);
        await rig.Caller.WaitForCallAsync(LeaseTargets.HolderResync);

        await cancellation.CancelAsync();

        await call.WaitAsync(Guard).Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task The_mark_ends_when_the_forwarded_call_returns(Member member)
    {
        await using var rig = await Rig.OwningAsync();

        (await Record.ExceptionAsync(() => PoolForwardedCall.RunAsync(() => rig.Call(Member.Resync, "peer-resource")))).Should().BeOfType<PluginHolderUnavailableException>();
        PoolForwardedCall.IsRunning.Should().BeFalse();
        await rig.Call(member, Resource);
        PoolForwardedCall.IsRunning.Should().BeFalse();
        await rig.Call(member, "peer-resource");

        rig.Plugin.Runs.Should().Equal(member);
        rig.HolderCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task A_mark_set_in_a_call_that_completes_synchronously_does_not_leak_to_its_caller()
    {
        await PoolForwardedCall.RunAsync(() => Task.CompletedTask);

        PoolForwardedCall.IsRunning.Should().BeFalse();
    }

    [Theory]
    [InlineData(Member.Typed, "", Source, "resourceId", false)]
    [InlineData(Member.Typed, null, Source, "resourceId", false)]
    [InlineData(Member.Typed, Resource, "", "deviceSourceId", false)]
    [InlineData(Member.Typed, Resource, null, "deviceSourceId", false)]
    [InlineData(Member.Raw, "", Source, "resourceId", false)]
    [InlineData(Member.Raw, Resource, "", "deviceSourceId", false)]
    [InlineData(Member.Raw, Resource, null, "deviceSourceId", false)]
    [InlineData(Member.Resync, "", Source, "resourceId", false)]
    [InlineData(Member.Resync, null, Source, "resourceId", false)]
    [InlineData(Member.Typed, "", Source, "resourceId", true)]
    [InlineData(Member.Raw, Resource, "", "deviceSourceId", true)]
    [InlineData(Member.Resync, null, Source, "resourceId", true)]
    public async Task Bad_arguments_throw_what_the_in_process_facade_throws(Member member, string? resourceId, string? deviceSourceId, string parameter, bool forwarded)
    {
        await using var rig = await Rig.OwningAsync();
        var inProcess = await Record.ExceptionAsync(() => InProcessOf(member, resourceId, deviceSourceId));

        var failure = await Record.ExceptionAsync(() => forwarded
            ? PoolForwardedCall.RunAsync(() => rig.Call(member, resourceId!, deviceSourceId!))
            : rig.Call(member, resourceId!, deviceSourceId!));

        failure.Should().BeAssignableTo<ArgumentException>().Which.ParamName.Should().Be(parameter);
        failure!.GetType().Should().Be(inProcess!.GetType());
        rig.Plugin.Runs.Should().BeEmpty();
        rig.HolderCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_missing_command_or_payload_throws_argument_null_without_a_call()
    {
        await using var rig = await Rig.OwningAsync();

        var typed = Record.Exception(() => { _ = rig.Ownership.SendDeviceCommandToHolderAsync(Resource, Source, null!, CancellationToken.None); });
        var name = Record.Exception(() => { _ = rig.Ownership.SendDeviceCommandToHolderAsync(Resource, Source, null!, "{}", CancellationToken.None); });
        var payload = Record.Exception(() => { _ = rig.Ownership.SendDeviceCommandToHolderAsync(Resource, Source, "toggle", null!, CancellationToken.None); });

        typed.Should().BeOfType<ArgumentNullException>().Which.ParamName.Should().Be("command");
        name.Should().BeOfType<ArgumentNullException>().Which.ParamName.Should().Be("commandName");
        payload.Should().BeOfType<ArgumentNullException>().Which.ParamName.Should().Be("payloadJson");
        rig.HolderCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task A_plugin_attached_before_the_stub_exists_and_one_attached_after_both_run_their_own_call()
    {
        var plugin = new OwnedPlugin();
        var request = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("t", "a.dll", "sha", "r", [], true, [], 0, [HostFacades.ConnectionOwnership], null, 10_000, null));
        var caller = new ScriptedPoolCaller();
        var time = new FakeTimeProvider();
        var calls = new HostCalls(TestIdentity.Of(request.InstanceId, Guid.NewGuid()), caller);
        var attachedLate = TestIdentity.Facades(request, calls, time, new RecordingLoggerFactory().CreateLogger("facades"));
        await using var attachedLateDisposal = attachedLate.Disposing();
        var early = attachedLate.TryGet<IPluginConnectionOwnership>();
        attachedLate.Attach(plugin);
        attachedLate.MarkPublished();
        var attachedFirst = TestIdentity.Facades(request, calls, time, new RecordingLoggerFactory().CreateLogger("facades"));
        await using var attachedFirstDisposal = attachedFirst.Disposing();
        attachedFirst.Attach(plugin);
        attachedFirst.MarkPublished();
        var late = attachedFirst.TryGet<IPluginConnectionOwnership>();
        caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse("lease-a", 27_000));
        caller.Script(LeaseTargets.Release, _ => new PoolEmpty());
        caller.Script(LeaseTargets.HolderResync, _ => new PoolEmpty());

        foreach (var ownership in new[] { early!, late! })
        {
            await using var lease = await ownership.TryAcquireAsync(Resource);
            await ownership.TriggerResyncOnHolderAsync(Resource, CancellationToken.None);
        }

        plugin.Runs.Should().Equal(Member.Resync, Member.Resync);
        caller.CallsTo(LeaseTargets.HolderResync).Should().BeEmpty();
    }

    [Fact]
    public async Task A_facade_nobody_asked_for_creates_no_stub_when_the_plugin_is_attached()
    {
        var request = new CreateInstanceRequest(Guid.NewGuid(), Guid.NewGuid(), new Dictionary<string, string>(), new ScopeGrant("t", "a.dll", "sha", "r", [], true, [], 0, [HostFacades.ConnectionOwnership], null, 10_000, null));
        var facades = TestIdentity.Facades(request, new HostCalls(TestIdentity.Of(request.InstanceId, Guid.NewGuid()), new ScriptedPoolCaller()), new FakeTimeProvider(), new RecordingLoggerFactory().CreateLogger("facades"));
        await using var facadesDisposal = facades.Disposing();

        facades.Attach(new OwnedPlugin());

        facades.TryGetCreated<IPluginConnectionOwnership>().Should().BeNull();
    }

    [Fact]
    public async Task A_disposed_stub_no_longer_runs_calls_in_the_plugin()
    {
        var rig = await Rig.OwningAsync();
        await rig.Ownership.DisposeAsync();

        await rig.Call(Member.Resync, Resource);

        rig.Plugin.Runs.Should().BeEmpty();
        rig.HolderCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task A_disposed_stub_keeps_no_reference_to_the_plugin()
    {
        var instanceId = Guid.NewGuid();
        var ownership = new PoolConnectionOwnership(
            instanceId,
            new HostCalls(TestIdentity.Of(instanceId, Guid.NewGuid()), new ScriptedPoolCaller()),
            new FakeTimeProvider(),
            new RecordingLoggerFactory().CreateLogger("ownership"));
        var plugin = AttachNewPlugin(ownership);
        plugin.IsAlive.Should().BeTrue();

        await ownership.DisposeAsync();
        for (var attempt = 0; attempt < 20 && plugin.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        plugin.IsAlive.Should().BeFalse();
        GC.KeepAlive(ownership);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AttachNewPlugin(PoolConnectionOwnership ownership)
    {
        var plugin = new OwnedPlugin();
        ownership.Attach(plugin);
        return new WeakReference(plugin);
    }

    private static string ExpectedArguments(Member member) =>
        member switch
        {
            Member.Typed => $"{Source}|light.on",
            Member.Raw => $"{Source}|toggle|{{}}",
            _ => string.Empty,
        };

    private static Task InProcessOf(Member member, string? resourceId, string? deviceSourceId)
    {
        IPluginConnectionOwnership inProcess = new ArgumentCheckingOwnership();
        return member switch
        {
            Member.Typed => inProcess.SendDeviceCommandToHolderAsync(resourceId!, deviceSourceId!, Command, CancellationToken.None),
            Member.Raw => inProcess.SendDeviceCommandToHolderAsync(resourceId!, deviceSourceId!, "toggle", "{}", CancellationToken.None),
            _ => inProcess.TriggerResyncOnHolderAsync(resourceId!, CancellationToken.None),
        };
    }

    private sealed class ArgumentCheckingOwnership : IPluginConnectionOwnership
    {
        public bool IsMultiReplica => true;

        public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrEmpty(resourceId);
            ArgumentException.ThrowIfNullOrEmpty(deviceSourceId);
            ArgumentNullException.ThrowIfNull(command);
            return Task.CompletedTask;
        }

        public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrEmpty(resourceId);
            ArgumentException.ThrowIfNullOrEmpty(deviceSourceId);
            ArgumentNullException.ThrowIfNull(commandName);
            ArgumentNullException.ThrowIfNull(payloadJson);
            return Task.CompletedTask;
        }

        public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrEmpty(resourceId);
            return Task.CompletedTask;
        }
    }

    private sealed class OwnedPlugin : IInputPlugin
    {
        private readonly object gate = new();
        private readonly List<Member> runs = [];
        private readonly List<string> arguments = [];

        public IReadOnlyList<Member> Runs
        {
            get
            {
                lock (gate)
                {
                    return runs.ToList();
                }
            }
        }

        public IReadOnlyList<string> Arguments
        {
            get
            {
                lock (gate)
                {
                    return arguments.ToList();
                }
            }
        }

        public Exception? Throws { get; set; }

        public Func<Task>? During { get; set; }

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => RunAsync(Member.Resync, string.Empty);

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            RunAsync(Member.Raw, $"{deviceSourceId}|{commandName}|{payloadJson}");

        public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken) =>
            RunAsync(Member.Typed, $"{deviceSourceId}|{command.Values.Single().Key}");

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private async Task RunAsync(Member member, string argument)
        {
            lock (gate)
            {
                runs.Add(member);
                arguments.Add(argument);
            }

            if (During is { } during)
            {
                await during().ConfigureAwait(false);
            }

            if (Throws is { } failure)
            {
                throw failure;
            }
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly Guid instanceId = Guid.NewGuid();
        private readonly string[] holderTargets = [LeaseTargets.HolderTypedCommand, LeaseTargets.HolderCommand, LeaseTargets.HolderResync];

        private Rig()
        {
            Time = new FakeTimeProvider();
            Plugin = new OwnedPlugin();
            Ownership = new PoolConnectionOwnership(instanceId, new HostCalls(TestIdentity.Of(instanceId, Guid.NewGuid()), Caller), Time, new RecordingLoggerFactory().CreateLogger("ownership"));
            Ownership.Attach(Plugin);
            Caller.Script(LeaseTargets.Release, _ => new PoolEmpty());
            foreach (var target in holderTargets)
            {
                Caller.Script(target, _ => new PoolEmpty());
            }

            Caller.Script(LeaseTargets.Acquire, _ => new LeaseAcquireResponse("lease-1", 27_000));
        }

        public Guid InstanceId => instanceId;

        public ScriptedPoolCaller Caller { get; } = new();

        public FakeTimeProvider Time { get; }

        public OwnedPlugin Plugin { get; }

        public PoolConnectionOwnership Ownership { get; }

        public IReadOnlyList<ScriptedCall> HolderCalls => Caller.Calls.Where(call => holderTargets.Contains(call.Target)).ToList();

        public static async Task<Rig> OwningAsync()
        {
            var rig = new Rig();
            var lease = await rig.Ownership.TryAcquireAsync(Resource);
            lease.Should().NotBeNull();
            return rig;
        }

        public Task Call(Member member, string resourceId) => Call(member, resourceId, Source);

        public Task Call(Member member, string resourceId, string deviceSourceId) =>
            member switch
            {
                Member.Typed => Ownership.SendDeviceCommandToHolderAsync(resourceId, deviceSourceId, Command, CancellationToken.None),
                Member.Raw => Ownership.SendDeviceCommandToHolderAsync(resourceId, deviceSourceId, "toggle", "{}", CancellationToken.None),
                _ => Ownership.TriggerResyncOnHolderAsync(resourceId, CancellationToken.None),
            };

        public ValueTask DisposeAsync() => Ownership.DisposeAsync();
    }
}
