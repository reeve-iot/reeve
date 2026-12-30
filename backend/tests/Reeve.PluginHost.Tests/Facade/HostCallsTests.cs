using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Storage;
using Xunit;

namespace Reeve.PluginHost.Tests.Facade;

public sealed class HostCallsTests
{
    private const string Target = "host.test-facade";

    private static readonly Guid InstanceId = Guid.Parse("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0");

    private static readonly Guid BindingId = Guid.Parse("a1b2c3d4-e5f6-4708-9a1b-2c3d4e5f6071");

    [Fact]
    public async Task A_permission_denial_becomes_the_permission_denied_exception_of_the_sdk()
    {
        var original = new PluginPermissionDeniedException("devices.read");
        var calls = Failing(HostFaultCodes.PermissionDenied, original.Message, (HostFaultData.Permission, "devices.read"));

        var failure = await Assert.ThrowsAsync<PluginPermissionDeniedException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Code.Should().Be("devices.read");
        failure.Message.Should().Be(original.Message);
    }

    [Fact]
    public async Task A_peer_that_is_not_available_keeps_its_message_and_type_id()
    {
        var original = new PeerPluginNotAvailableException("acme.peer");
        var calls = Failing(HostFaultCodes.PeerNotAvailable, original.Message, (HostFaultData.PluginTypeId, "acme.peer"));

        var failure = await Assert.ThrowsAsync<PeerPluginNotAvailableException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.PluginTypeId.Should().Be(original.PluginTypeId);
        failure.Message.Should().Be(original.Message);
    }

    [Fact]
    public async Task A_peer_that_is_not_available_keeps_its_detail()
    {
        var original = new PeerPluginNotAvailableException("acme.peer", "No instance is running.");
        var calls = Failing(
            HostFaultCodes.PeerNotAvailable,
            original.Message,
            (HostFaultData.PluginTypeId, "acme.peer"),
            (HostFaultData.Detail, "No instance is running."));

        var failure = await Assert.ThrowsAsync<PeerPluginNotAvailableException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.PluginTypeId.Should().Be(original.PluginTypeId);
        failure.Message.Should().Be(original.Message);
    }

    [Fact]
    public async Task An_ambiguous_peer_keeps_its_message_type_id_and_match_count()
    {
        var original = new PeerPluginAmbiguousException("acme.peer", 3);
        var calls = Failing(
            HostFaultCodes.PeerAmbiguous,
            original.Message,
            (HostFaultData.PluginTypeId, "acme.peer"),
            (HostFaultData.MatchCount, "3"));

        var failure = await Assert.ThrowsAsync<PeerPluginAmbiguousException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.PluginTypeId.Should().Be(original.PluginTypeId);
        failure.MatchCount.Should().Be(original.MatchCount);
        failure.Message.Should().Be(original.Message);
    }

    [Fact]
    public async Task A_failed_peer_call_becomes_a_peer_invoke_exception_with_its_message()
    {
        var calls = Failing(HostFaultCodes.PeerFailed, "The call depth limit was exceeded.");

        var failure = await Assert.ThrowsAsync<PeerInvokeException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Message.Should().Be("The call depth limit was exceeded.");
    }

    [Fact]
    public async Task An_invalid_argument_becomes_an_argument_exception_with_its_message()
    {
        var calls = Failing(HostFaultCodes.ArgumentInvalid, "The value is wrong.");

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Message.Should().Be("The value is wrong.");
    }

    [Fact]
    public async Task An_invalid_operation_becomes_an_invalid_operation_exception_with_its_message()
    {
        var calls = Failing(HostFaultCodes.InvalidOperation, "Not now.");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Message.Should().Be("Not now.");
    }

    [Fact]
    public async Task An_unprotect_that_failed_becomes_a_cryptographic_exception_with_its_message()
    {
        var calls = Failing(HostFaultCodes.CryptographyFailed, "The key ring was lost.");

        var failure = await Assert.ThrowsAsync<System.Security.Cryptography.CryptographicException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Message.Should().Be("The key ring was lost.");
    }

    [Fact]
    public async Task A_refused_operation_becomes_a_not_supported_exception_with_its_message()
    {
        var calls = Failing(HostFaultCodes.NotSupported, "Not here.");

        var failure = await Assert.ThrowsAsync<NotSupportedException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Message.Should().Be("Not here.");
    }

    [Fact]
    public async Task A_cancellation_by_the_host_becomes_an_operation_canceled_exception_with_its_message()
    {
        var calls = Failing(HostFaultCodes.HostCancelled, "The facade gave up.");

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Message.Should().Be("The facade gave up.");
    }

    [Fact]
    public async Task An_exceeded_deadline_becomes_a_timeout_exception_with_its_message()
    {
        var calls = Failing(PoolCallCodes.DeadlineExceeded, "The call did not finish in time.");

        var failure = await Assert.ThrowsAsync<TimeoutException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Message.Should().Be("The call did not finish in time.");
    }

    [Fact]
    public async Task A_request_that_is_too_large_becomes_an_argument_exception_that_names_the_target()
    {
        var calls = Failing(PoolCallCodes.RequestTooLarge, "The request does not fit into a frame of 1048576 bytes.");

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Message.Should().Be("The value passed to host.test-facade does not fit into one call of 1048576 bytes.");
    }

    [Fact]
    public async Task An_unknown_code_becomes_a_host_call_failure_that_names_the_target_and_the_code()
    {
        var calls = Failing(HostFaultCodes.HostFailed, "IOException: boom");

        var failure = await Assert.ThrowsAsync<HostCallFailedException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Code.Should().Be(HostFaultCodes.HostFailed);
        failure.Message.Should().Contain(Target).And.Contain(HostFaultCodes.HostFailed).And.Contain("IOException: boom");
    }

    [Fact]
    public async Task An_unknown_code_keeps_the_data_of_the_failure()
    {
        var calls = Failing("acme_fault", "It failed.", ("reason", "quota"), ("limit", "5"));

        var failure = await Assert.ThrowsAsync<HostCallFailedException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Code.Should().Be("acme_fault");
        failure.Data.Should().Equal(new Dictionary<string, string> { ["reason"] = "quota", ["limit"] = "5" });
    }

    [Fact]
    public async Task A_failure_without_data_has_empty_data_and_never_null()
    {
        var calls = Failing("acme_fault", "It failed.");

        var failure = await Assert.ThrowsAsync<HostCallFailedException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Data.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fault_whose_data_is_missing_a_required_member_is_a_host_call_failure()
    {
        var calls = Failing(HostFaultCodes.PermissionDenied, "Denied.");

        var failure = await Assert.ThrowsAsync<HostCallFailedException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Code.Should().Be(HostFaultCodes.PermissionDenied);
    }

    [Fact]
    public async Task An_ordered_call_maps_a_fault_the_same_way()
    {
        var calls = Failing(HostFaultCodes.InvalidOperation, "Not now.");

        await Assert.ThrowsAsync<InvalidOperationException>(() => calls.OrderedAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));
    }

    [Fact]
    public void A_blocking_call_maps_a_fault_the_same_way()
    {
        var calls = Failing(HostFaultCodes.NotSupported, "Not here.");

        var blocking = () => calls.Blocking(Target, new PoolEmpty(), Empty, Empty);

        blocking.Should().Throw<NotSupportedException>().WithMessage("Not here.");
    }

    [Fact]
    public void A_blocking_call_answers_the_response_and_carries_the_owner()
    {
        var caller = new ScriptedCaller(null);
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), caller);

        calls.Blocking(Target, new PoolEmpty(), Empty, Empty);

        caller.Options.Should().ContainSingle().Which.Owner.Should().Be(PoolOwners.Instance(InstanceId));
    }

    [Fact]
    public void A_blocking_host_call_carries_the_deadline_it_was_given()
    {
        var caller = new ScriptedCaller(null);
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), caller);
        var deadline = TimeSpan.FromSeconds(5);

        calls.Blocking(Target, new PoolEmpty(), Empty, Empty, deadline);
        calls.Blocking(Target, new PoolEmpty(), Empty, Empty);

        caller.Options.Select(options => options.Deadline).Should().Equal(deadline, PoolDeadlines.Call);
        caller.Options.Should().OnlyContain(options => options.Class == PoolCallClass.Urgent && options.Lane == null && options.Owner == PoolOwners.Instance(InstanceId));
    }

    [Fact]
    public async Task A_blocking_call_reaches_the_gate_as_urgent_and_an_awaited_call_does_not()
    {
        var caller = new ScriptedCaller(null);
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), caller);

        calls.Blocking(Target, new PoolEmpty(), Empty, Empty);
        await calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);

        caller.Options.Select(options => options.Class).Should().Equal(PoolCallClass.Urgent, PoolCallClass.Normal);
    }

    [Fact]
    public async Task A_cancelled_token_stays_a_cancellation()
    {
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), new ScriptedCaller(null));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var call = () => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, cancelled.Token);

        await call.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_gated_call_carries_the_owner_and_no_lane()
    {
        var caller = new ScriptedCaller(null);
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), caller);

        await calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);

        caller.Options.Should().ContainSingle().Which.Should().Be(new PoolCallOptions(PoolDeadlines.Call, null, PoolOwners.Instance(InstanceId), PoolCallClass.Normal, new PoolRoute.Instance(InstanceId)));
    }

    [Fact]
    public async Task An_instance_host_call_has_the_instance_as_owner_as_lane_and_as_route_and_names_no_binding()
    {
        var caller = new ScriptedCaller(null);
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), caller);

        await calls.OrderedAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);
        await calls.OrderedAsync(Target, () => new PoolEmpty(), Empty, Empty, CancellationToken.None);
        await calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);

        caller.Options.Take(2).Should().OnlyContain(options =>
            options.Owner == PoolOwners.Instance(InstanceId) && options.Route == new PoolRoute.Instance(InstanceId) && options.Binding == null && options.Lane == PoolOwners.Lane(InstanceId) && options.Lane != PoolOwners.Instance(InstanceId));
        caller.Options[2].Should().Be(new PoolCallOptions(PoolDeadlines.Call, null, PoolOwners.Instance(InstanceId), PoolCallClass.Normal, new PoolRoute.Instance(InstanceId)));
    }

    [Fact]
    public async Task A_type_scope_host_call_has_the_type_as_owner_and_its_binding_as_lane()
    {
        var caller = new ScriptedCaller(null);
        var identity = new HostCallIdentity(Guid.NewGuid(), BindingId, PoolOwners.Type("Vendor.Thing"), false);
        var calls = new HostCalls(identity, caller);

        await calls.OrderedAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);
        await calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);

        caller.Options[0].Should().Be(new PoolCallOptions(PoolDeadlines.Call, PoolOwners.Lane(BindingId), PoolOwners.Type("Vendor.Thing"), PoolCallClass.Normal, new PoolRoute.Binding(BindingId)));
        caller.Options[1].Should().Be(new PoolCallOptions(PoolDeadlines.Call, null, PoolOwners.Type("Vendor.Thing"), PoolCallClass.Normal, new PoolRoute.Binding(BindingId)));
    }

    [Fact]
    public async Task A_call_with_its_own_deadline_carries_it()
    {
        var caller = new ScriptedCaller(null);
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), caller);

        await calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None, TimeSpan.FromMinutes(5));

        caller.Options.Should().ContainSingle().Which.Deadline.Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task A_request_with_a_null_in_a_required_member_reaches_the_plugin_as_a_failed_host_call_without_the_value()
    {
        await using var rig = await PoolRig.StartAsync();
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), rig.Caller);
        var request = new CacheSetRequest(InstanceId, null!, "recognisable-value", null);

        var failure = await Assert.ThrowsAsync<HostCallFailedException>(
            () => calls.CallAsync(Target, request, PoolPluginJson.Default.CacheSetRequest, Empty, CancellationToken.None));

        failure.Code.Should().Be(PoolCallCodes.MalformedRequest);
        failure.Message.Should().Contain(Target).And.Contain("CacheSetRequest").And.Contain("'key'").And.NotContain("recognisable-value");
    }

    [Fact]
    public async Task Every_host_call_of_a_scope_carries_its_binding_and_every_one_of_an_instance_names_the_instance()
    {
        var ofScope = await RoutesOfEveryCallAsync(TestIdentity.OfType("Vendor.Thing", BindingId));
        var ofInstance = await RoutesOfEveryCallAsync(TestIdentity.Of(InstanceId, BindingId));

        ofScope.Should().HaveCount(7).And.OnlyContain(route => route == new PoolRoute.Binding(BindingId));
        ofInstance.Should().HaveCount(7).And.OnlyContain(route => route == new PoolRoute.Instance(InstanceId));
    }

    [Fact]
    public async Task Only_an_ordered_call_of_an_instance_that_says_so_may_be_repeated()
    {
        var caller = new ScriptedCaller(null);
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), caller);
        var scoped = new HostCalls(TestIdentity.OfType("Vendor.Thing", BindingId), caller);

        await calls.OrderedAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None, mayRepeat: true);
        await calls.OrderedAsync(Target, () => new PoolEmpty(), Empty, Empty, CancellationToken.None, mayRepeat: true);
        await calls.OrderedAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);
        await scoped.OrderedAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None, mayRepeat: true);

        caller.Options.Select(options => options.Route).Should().Equal(
            new PoolRoute.Instance(InstanceId, true), new PoolRoute.Instance(InstanceId, true), new PoolRoute.Instance(InstanceId), new PoolRoute.Binding(BindingId));
    }

    [Fact]
    public async Task A_closed_host_calls_refuses_without_sending()
    {
        var caller = new ScriptedCaller(null);
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), caller);
        calls.Close();

        var ordered = () => calls.OrderedAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);
        var orderedBuilt = () => calls.OrderedAsync(Target, () => new PoolEmpty(), Empty, Empty, CancellationToken.None);
        var plain = () => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);
        var built = () => calls.CallAsync(Target, () => new PoolEmpty(), Empty, Empty, CancellationToken.None);
        var blocking = () => calls.Blocking(Target, new PoolEmpty(), Empty, Empty);

        await ordered.Should().ThrowAsync<ObjectDisposedException>().WithMessage($"*{InstanceId:N}*");
        await orderedBuilt.Should().ThrowAsync<ObjectDisposedException>();
        await plain.Should().ThrowAsync<ObjectDisposedException>();
        await built.Should().ThrowAsync<ObjectDisposedException>();
        blocking.Should().Throw<ObjectDisposedException>();
        caller.Options.Should().BeEmpty();
    }

    [Fact]
    public void Every_fault_code_the_backend_can_send_has_a_decision()
    {
        var data = new Dictionary<string, string>
        {
            [HostFaultData.Permission] = "devices.read",
            [HostFaultData.PluginTypeId] = "acme.peer",
            [HostFaultData.Detail] = "detail",
            [HostFaultData.MatchCount] = "2",
            [HostFaultData.Resource] = HostLimitResources.Handles,
            [HostFaultData.Limit] = "4",
        };
        var undecided = new List<string>();
        var codes = FaultCodes().ToList();
        codes.Select(entry => entry.Code).Should().Contain([HostFaultCodes.LimitReached, PoolCallCodes.Busy, PluginCallCodes.InstanceUnknown, PluginCallCodes.ValueNotCarried]);

        foreach (var (owner, code) in codes)
        {
            var mapped = HostCalls.ToPluginException(new PoolCallException(code, "failed", data), Target);
            mapped = PoolStorageFaults.ToPluginException(mapped);
            var deliberate = HostCalls.InternalFailureCodes.Contains(code);
            if (mapped is HostCallFailedException != deliberate)
            {
                undecided.Add($"{owner}.{code}");
            }
        }

        undecided.Should().BeEmpty("a code reaches a plugin as a public exception type or is on the deliberate list, never both and never neither");
    }

    [Fact]
    public async Task A_value_the_host_cannot_carry_is_an_argument_exception()
    {
        var calls = Failing(PluginCallCodes.ValueNotCarried, "The value does not bind to DeviceEventRequest.");

        var failure = await Assert.ThrowsAnyAsync<ArgumentException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Message.Should().Contain("does not bind to DeviceEventRequest");
    }

    [Theory]
    [InlineData(HostLimitResources.Handles, 64)]
    public async Task A_reached_limit_is_an_invalid_operation_naming_the_resource(string resource, int limit)
    {
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), new ScriptedCaller(HostLimitRefusal.Reached(resource, limit)));

        var failure = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None));

        failure.Message.Should().Contain(resource).And.Contain(limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        failure.Should().NotBeOfType<HostCallFailedException>();
    }

    private static IEnumerable<(string Owner, string Code)> FaultCodes()
    {
        var classes = typeof(HostFaultCodes).Assembly.GetTypes()
            .Where(type => type.IsAbstract && type.IsSealed && type.IsPublic && type.Name.EndsWith("Codes", StringComparison.Ordinal));
        foreach (var type in classes)
        {
            foreach (var field in type.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Where(field => field.IsLiteral))
            {
                var code = (string)field.GetRawConstantValue()!;
                if (!BackendToPoolOnlyCodes.Contains(code) && !AnswersToPoolFileCallsCodes.Contains(code))
                {
                    yield return (type.Name, code);
                }
            }
        }
    }

    [Fact]
    public async Task A_call_goes_where_its_route_says_and_by_the_instance_of_the_caller_without_one()
    {
        var caller = new ScriptedCaller(null);
        var calls = new HostCalls(TestIdentity.Of(InstanceId, BindingId), caller);

        await calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);
        await calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None, route: new PoolRoute.Replica("replica-a"));

        caller.Options.Select(options => options.Route).Should().Equal(new PoolRoute.Instance(InstanceId), new PoolRoute.Replica("replica-a"));
    }

    private static readonly HashSet<string> BackendToPoolOnlyCodes =
    [
        PluginCallCodes.AssemblyNotLoadable,
        PluginCallCodes.FilesUnavailable,
        PluginCallCodes.PythonUnfit,
        PluginCallCodes.TypeNotFound,
        PluginCallCodes.FactoryFailed,
        PluginCallCodes.HostTypeMissing,
        PluginCallCodes.InstanceExists,
        PluginCallCodes.PreviousCopyRunning,
        PluginCallCodes.InstanceRestarted,
        PluginCallCodes.CapabilityMissing,
        PluginCallCodes.PluginFailed,
        PluginCallCodes.PluginNotSupported,
        PluginCallCodes.PluginArgumentInvalid,
        PluginCallCodes.PluginForwardedAgain,
        PluginCallCodes.PoolNotRunning,
        PluginCallCodes.DeclarationMismatch,
        PluginCallCodes.FlowUnknown,
        PluginCallCodes.SubscriberUnknown,
        PluginCallCodes.SessionUnknown,
    ];

    private static readonly HashSet<string> AnswersToPoolFileCallsCodes =
    [
        PluginFilesCodes.NotOffered,
        PluginFilesCodes.Unreadable,
    ];

    private static JsonTypeInfo<PoolEmpty> Empty => PoolProtocolJson.Default.PoolEmpty;

    private static async Task<IReadOnlyList<PoolRoute?>> RoutesOfEveryCallAsync(HostCallIdentity identity)
    {
        var caller = new ScriptedCaller(null);
        var calls = new HostCalls(identity, caller);

        await calls.OrderedAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);
        await calls.OrderedAsync(Target, () => new PoolEmpty(), Empty, Empty, CancellationToken.None);
        await calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None);
        await calls.CallAsync(Target, () => new PoolEmpty(), Empty, Empty, CancellationToken.None);
        await calls.CallAsync(Target, new PoolEmpty(), Empty, Empty, CancellationToken.None, callClass: PoolCallClass.Urgent);
        await calls.UnboundedAsync(Target, new PoolEmpty(), Empty, Empty, "work", CancellationToken.None);
        calls.Blocking(Target, new PoolEmpty(), Empty, Empty);

        return [.. caller.Options.Select(options => options.Route)];
    }

    private static HostCalls Failing(string code, string message, params (string Key, string Value)[] data) =>
        new(TestIdentity.Of(InstanceId, BindingId), new ScriptedCaller(new PoolCallException(code, message, data.ToDictionary(pair => pair.Key, pair => pair.Value))));

    private sealed class ScriptedCaller(PoolCallException? failure) : IPoolCaller
    {
        public List<PoolCallOptions> Options { get; } = [];

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Options.Add(options);
            return failure is null ? Task.FromResult((TResponse)(object)new PoolEmpty()) : Task.FromException<TResponse>(failure);
        }
    }
}
