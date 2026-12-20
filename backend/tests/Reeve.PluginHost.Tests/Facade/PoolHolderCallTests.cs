using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Facade;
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
    public async Task A_holder_call_inside_a_forwarded_call_is_refused_already_forwarded(Member member)
    {
        await using var rig = await Rig.OwningAsync();

        var refused = await Record.ExceptionAsync(() => PoolForwardedCall.RunAsync(() => rig.Call(member, Resource)));
        var unowned = await Record.ExceptionAsync(() => PoolForwardedCall.RunAsync(() => rig.Call(member, "other-resource")));

        foreach (var failure in new[] { refused, unowned })
        {
            failure.Should().BeOfType<PluginHolderUnavailableException>().Which.Reason.Should().Be(PluginHolderUnavailableReason.AlreadyForwarded);
        }

        ((PluginHolderUnavailableException)refused!).ResourceId.Should().Be(Resource);
        ((PluginHolderUnavailableException)unowned!).ResourceId.Should().Be("other-resource");
        rig.Plugin.Runs.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_call_for_a_resource_the_instance_holds_runs_in_the_plugin_and_its_exception_comes_back_unchanged(Member member)
    {
        await using var rig = await Rig.OwningAsync();

        await rig.Call(member, Resource);
        var refusal = new InvalidOperationException("the plugin refused");
        rig.Plugin.Throws = refusal;
        var failure = await Record.ExceptionAsync(() => rig.Call(member, Resource));

        rig.Plugin.Runs.Should().Equal(member, member);
        rig.Plugin.Arguments.Should().OnlyContain(arguments => arguments == ExpectedArguments(member));
        failure.Should().BeSameAs(refusal);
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
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_call_for_a_resource_the_instance_does_not_hold_has_no_holder(Member member)
    {
        await using var rig = await Rig.OwningAsync();

        var failure = await Record.ExceptionAsync(() => rig.Call(member, "peer-resource"));

        var unavailable = failure.Should().BeOfType<PluginHolderUnavailableException>().Subject;
        unavailable.Reason.Should().Be(PluginHolderUnavailableReason.NoHolder);
        unavailable.ResourceId.Should().Be("peer-resource");
        rig.Plugin.Runs.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_call_for_a_resource_whose_lease_was_disposed_has_no_holder(Member member)
    {
        await using var rig = await Rig.OwningAsync();
        await rig.Lease.DisposeAsync();

        var failure = await Record.ExceptionAsync(() => rig.Call(member, Resource));

        failure.Should().BeOfType<PluginHolderUnavailableException>().Which.Reason.Should().Be(PluginHolderUnavailableReason.NoHolder);
        rig.Plugin.Runs.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Members))]
    public async Task A_call_before_the_plugin_is_attached_has_no_holder(Member member)
    {
        await using var ownership = new PoolConnectionOwnership(new RecordingLoggerFactory().CreateLogger("ownership"));
        await using var lease = await ownership.TryAcquireAsync(Resource);

        var failure = await Record.ExceptionAsync(() => Call(ownership, member, Resource, Source));

        failure.Should().BeOfType<PluginHolderUnavailableException>().Which.Reason.Should().Be(PluginHolderUnavailableReason.NoHolder);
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
        var unheld = await Record.ExceptionAsync(() => rig.Call(member, "peer-resource"));

        unheld.Should().BeOfType<PluginHolderUnavailableException>().Which.Reason.Should().Be(PluginHolderUnavailableReason.NoHolder);
        rig.Plugin.Runs.Should().Equal(member);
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
    }

    [Fact]
    public async Task A_disposed_stub_no_longer_runs_calls_in_the_plugin()
    {
        var rig = await Rig.OwningAsync();
        await rig.Ownership.DisposeAsync();

        var failure = await Record.ExceptionAsync(() => rig.Call(Member.Resync, Resource));

        failure.Should().BeOfType<PluginHolderUnavailableException>().Which.Reason.Should().Be(PluginHolderUnavailableReason.NoHolder);
        rig.Plugin.Runs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_disposed_stub_keeps_no_reference_to_the_plugin()
    {
        var ownership = new PoolConnectionOwnership(new RecordingLoggerFactory().CreateLogger("ownership"));
        var plugin = AttachNewPlugin(ownership);
        plugin.IsAlive.Should().BeTrue();

        await ownership.DisposeAsync();
        await Unloaded.WaitAsync(plugin, "the plugin the disposed stub attached");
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

    private static Task Call(PoolConnectionOwnership ownership, Member member, string resourceId, string deviceSourceId) =>
        member switch
        {
            Member.Typed => ownership.SendDeviceCommandToHolderAsync(resourceId, deviceSourceId, Command, CancellationToken.None),
            Member.Raw => ownership.SendDeviceCommandToHolderAsync(resourceId, deviceSourceId, "toggle", "{}", CancellationToken.None),
            _ => ownership.TriggerResyncOnHolderAsync(resourceId, CancellationToken.None),
        };

    private sealed class Rig : IAsyncDisposable
    {
        private Rig()
        {
            Plugin = new OwnedPlugin();
            Ownership = new PoolConnectionOwnership(new RecordingLoggerFactory().CreateLogger("ownership"));
            Ownership.Attach(Plugin);
        }

        public OwnedPlugin Plugin { get; }

        public PoolConnectionOwnership Ownership { get; }

        public IPluginConnectionLease Lease { get; private set; } = null!;

        public static async Task<Rig> OwningAsync()
        {
            var rig = new Rig();
            rig.Lease = (await rig.Ownership.TryAcquireAsync(Resource))!;
            rig.Lease.Should().NotBeNull();
            return rig;
        }

        public Task Call(Member member, string resourceId) => Call(member, resourceId, Source);

        public Task Call(Member member, string resourceId, string deviceSourceId) => PoolHolderCallTests.Call(Ownership, member, resourceId, deviceSourceId);

        public ValueTask DisposeAsync() => Ownership.DisposeAsync();
    }
}
