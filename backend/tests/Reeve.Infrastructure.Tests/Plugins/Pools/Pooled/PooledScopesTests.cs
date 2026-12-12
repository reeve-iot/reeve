using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledScopesTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static Task<PoolEmpty> EchoAsync(PooledScope scope, TimeSpan? deadline = null, string? work = null, CancellationToken cancellationToken = default) =>
        scope.CallAsync(
            ScopeRig.EchoTarget,
            new PoolEmpty(),
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            deadline ?? TimeSpan.FromSeconds(5),
            cancellationToken,
            work).WaitAsync(HangGuard, cancellationToken);

    private static Task<PoolEmpty> ParkAsync(PooledScope scope, string? work = null, CancellationToken cancellationToken = default) =>
        scope.CallAsync(
            FakePool.ParkTarget,
            new PoolEmpty(),
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            cancellationToken,
            work);

    private static IReadOnlyCollection<string> ThrowingPermissions() => throw new InvalidOperationException("The host services are gone.");

    private static PluginEgressGate NewGate(Guid subjectId) =>
        new(
            new PluginConnectPolicy(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["*.example.test"])), LanOnlyThroughOwnerAddresses: false),
            ScopeRig.TypeId, subjectId, null, NullLogger.Instance, new OpenEgressAlerts(), null, 4096);

    [Fact]
    public async Task Opening_a_scope_binds_before_the_open_call_and_unbinds_when_it_fails()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        Guid bindingId = default;
        var foundInOpen = false;
        string? hostRefusal = null;
        rig.FailOpen = true;
        rig.OnOpen = async (request, _) =>
        {
            bindingId = request.BindingId;
            foundInOpen = rig.Bindings.Find(request.BindingId, rig.Replica.ReplicaId) is not null;
            try
            {
                await rig.HostCallAsync(LeaseTargets.Acquire, new LeaseAcquireRequest(request.SubjectId, "r"), PoolLeaseJson.Default.LeaseAcquireRequest, request.BindingId);
            }
            catch (PoolCallException exception)
            {
                hostRefusal = exception.Code;
            }
        };

        var open = () => rig.OpenAsync();

        var failure = await open.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be("plugin_failed");
        foundInOpen.Should().BeTrue();
        hostRefusal.Should().Be(HostFaultCodes.FacadeNotGranted, "the binding was found, and a type binding is refused by an instance-only target");
        rig.Bindings.Find(bindingId, rig.Replica.ReplicaId).Should().BeNull();
        rig.Closed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_grant_carries_the_configured_cache_limit()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting, cacheMaxEntries: 7);
        int? limit = null;
        rig.OnOpen = (request, _) =>
        {
            limit = request.Grant.CacheMaxEntries;
            return Task.CompletedTask;
        };

        await rig.OpenAsync();

        limit.Should().Be(7);
    }

    [Fact]
    public async Task A_cancelled_open_unbinds_and_closes_the_scope_in_the_pool()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnOpen = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        using var cancel = new CancellationTokenSource();
        var opening = rig.Scopes.OpenAsync(rig.RequestFor(), cancel.Token);
        await entered.Task.WaitAsync(HangGuard);

        await cancel.CancelAsync();

        await opening.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        await rig.WaitForClosedAsync(1);
        var opened = rig.Opened.Single();
        rig.Closed.Single().BindingId.Should().Be(opened.BindingId);
        rig.Bindings.Find(opened.BindingId, rig.Replica.ReplicaId).Should().BeNull();
        rig.Cleanup.Calls.Should().ContainSingle(binding => binding.BindingId == opened.BindingId);
    }

    [Fact]
    public async Task An_open_that_times_out_unbinds_and_closes_the_scope_in_the_pool()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnOpen = async (_, cancellationToken) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        var opening = rig.Scopes.OpenAsync(rig.RequestFor(), CancellationToken.None);
        await entered.Task.WaitAsync(HangGuard);
        await rig.Time.WaitForTimerAsync(PoolDeadlines.Call);

        rig.Time.Advance(PoolDeadlines.Call);

        await opening.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<TimeoutException>();
        await rig.WaitForClosedAsync(1);
        var opened = rig.Opened.Single();
        rig.Closed.Single().BindingId.Should().Be(opened.BindingId);
        rig.Bindings.Find(opened.BindingId, rig.Replica.ReplicaId).Should().BeNull();
        rig.Cleanup.Calls.Should().ContainSingle(binding => binding.BindingId == opened.BindingId);
    }

    [Fact]
    public async Task An_open_the_pool_refused_sends_no_close()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        rig.FailOpen = true;

        var open = () => rig.OpenAsync();

        await open.Should().ThrowAsync<PooledPluginCallException>();
        rig.Calls.CountOf(ScopeTargets.Close).Should().Be(0);
        rig.Closed.Should().BeEmpty();
        rig.Cleanup.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task A_changed_assembly_file_gets_another_hash_on_the_next_open()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var path = rig.NewAssembly([1, 2, 3]);

        var first = await rig.OpenAsync(rig.RequestFor(assemblyPath: path));
        var second = await rig.OpenAsync(rig.RequestFor(assemblyPath: path));
        await File.WriteAllBytesAsync(path, [9, 8, 7, 6], TestContext.Current.CancellationToken);
        var third = await rig.OpenAsync(rig.RequestFor(assemblyPath: path));

        var hashes = rig.Calls.RequestsTo<OpenScopeRequest>(ScopeTargets.Open).Select(request => request.Grant.AssemblySha256).ToList();
        hashes.Should().HaveCount(3);
        hashes[1].Should().Be(hashes[0]);
        hashes[2].Should().NotBe(hashes[0]);
    }

    [Fact]
    public async Task A_scope_is_served_by_the_replica_it_was_opened_on()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var scope = await rig.OpenAsync();
        var first = rig.Replica;

        await rig.LosePoolAsync();
        await rig.PassGraceAsync();
        await rig.ConnectNewPoolAsync(2);

        rig.Replica.ReplicaId.Should().NotBe(first.ReplicaId);
        var call = () => EchoAsync(scope);
        var failure = await call.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        rig.Reached.Should().BeEmpty();
        rig.CallerOf(rig.Replica).CountOf(ScopeRig.EchoTarget).Should().Be(0);
    }

    [Fact]
    public async Task A_scope_call_after_its_replica_is_lost_fails_as_pool_not_running_without_reaching_a_session()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var scope = await rig.OpenAsync();
        await rig.LosePoolAsync();

        var call = () => EchoAsync(scope);

        var failure = await call.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.Which.Message.Should().Be(rig.Failures.PoolNotRunningText(PoolIds.Default));
        rig.Calls.CountOf(ScopeRig.EchoTarget).Should().Be(0);
    }

    [Fact]
    public async Task An_open_on_a_replica_that_does_not_host_the_pool_fails_as_not_pool_host_without_waiting()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        await rig.LosePoolAsync();
        rig.Refusals.RefusingPool(PoolIds.Default, "The plugin type 'scope.fixture' runs in the pool 'default', hosted by replica 'reeve-1'.");

        var open = () => rig.OpenAsync();

        var failure = await open.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be("not_pool_host");
        failure.Which.Message.Should().Be("The plugin type 'scope.fixture' runs in the pool 'default', hosted by replica 'reeve-1'.");
        rig.ScopeWaits.Waits.Should().Be(0);
    }

    [Fact]
    public async Task An_open_on_a_replica_that_hosts_no_session_of_the_pool_still_fails_as_pool_not_running_when_the_rule_does_not_hold()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        await rig.LosePoolAsync();

        var open = () => rig.OpenAsync();

        var failure = await open.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Which.Message.Should().Be(rig.Failures.PoolNotRunningText(PoolIds.Default));
    }

    [Fact]
    public async Task A_scope_call_carries_the_type_owner_and_its_binding()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var scope = await rig.OpenAsync();
        var work = PoolOwners.TypeWork(scope.PluginTypeId, PoolWork.Blocks);

        await EchoAsync(scope).WaitAsync(HangGuard);
        await EchoAsync(scope, work: PoolWork.Blocks).WaitAsync(HangGuard);

        rig.Calls.OwnersOf(ScopeRig.EchoTarget).Should().Equal(PoolOwners.Type(ScopeRig.TypeId), work);
        rig.Calls.ClassOf(ScopeRig.EchoTarget).Should().OnlyContain(callClass => callClass == PoolCallClass.Normal);
        rig.Calls.OptionsOf(ScopeRig.EchoTarget).Should().OnlyContain(options => options.Binding == scope.BindingId && options.Lane == null);
        rig.Reached.Select(entry => entry.Binding).Should().OnlyContain(binding => binding == scope.BindingId.ToString("N"));
    }

    [Fact]
    public async Task A_work_owner_call_carries_its_work()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var scope = await rig.OpenAsync();

        await EchoAsync(scope).WaitAsync(HangGuard);
        await EchoAsync(scope, work: PoolWork.Flow).WaitAsync(HangGuard);

        rig.Calls.OptionsOf(ScopeRig.EchoTarget).Select(options => options.Work).Should().Equal(null, PoolWork.Flow);
    }

    [Fact]
    public async Task Calls_under_a_work_owner_do_not_take_the_places_of_the_type_s_other_calls()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var scope = await rig.OpenAsync();
        var parked = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner).Select(_ => ParkAsync(scope, work: PoolWork.Blocks)).ToList();
        await rig.Pool.WaitForParkedAsync(PoolCallLimits.MaxOutstandingPerOwner).WaitAsync(HangGuard);

        await EchoAsync(scope).WaitAsync(HangGuard);
        var another = await rig.OpenAsync();

        another.BindingId.Should().NotBe(scope.BindingId);
        rig.Pool.ReleaseParked(PoolCallLimits.MaxOutstandingPerOwner);
        await Task.WhenAll(parked).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task A_scope_opens_and_closes_while_the_type_s_own_calls_fill_its_places()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var scope = await rig.OpenAsync();
        var busy = await rig.OpenAsync();
        var parked = Enumerable.Range(0, PoolCallLimits.MaxOutstandingPerOwner).Select(_ => ParkAsync(busy)).ToList();
        await rig.Pool.WaitForParkedAsync(PoolCallLimits.MaxOutstandingPerOwner).WaitAsync(HangGuard);

        var another = await rig.OpenAsync();
        await ScopeRig.CloseAsync(scope);

        another.BindingId.Should().NotBe(scope.BindingId);
        rig.Closed.Should().ContainSingle(closed => closed.BindingId == scope.BindingId);
        rig.Calls.OwnersOf(ScopeTargets.Open).Should().OnlyContain(owner => owner == null);
        rig.Calls.OwnersOf(ScopeTargets.Close).Should().OnlyContain(owner => owner == null);
        rig.Pool.ReleaseParked(PoolCallLimits.MaxOutstandingPerOwner);
        await Task.WhenAll(parked.Select(call => call.WaitAsync(HangGuard)));
    }

    [Fact]
    public async Task A_scope_whose_host_services_hold_no_facade_opens_with_an_empty_grant()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var fakes = PoolHostFakes.Create();
        fakes.Host.GrantedPermissions.Returns(new List<string>());

        var scope = await rig.OpenAsync(rig.RequestFor(fakes.Host));

        var grant = rig.Calls.RequestsTo<OpenScopeRequest>(ScopeTargets.Open).Single().Grant;
        grant.Facades.Should().BeEmpty();
        grant.GrantedPermissions.Should().BeEmpty();
        (grant.Egress is null).Should().BeTrue("a host bag without an egress gate gets no proxy settings");
    }

    [Fact]
    public async Task A_scope_exposes_the_hash_it_sent()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);

        var scope = await rig.OpenAsync();

        var sent = rig.Calls.RequestsTo<OpenScopeRequest>(ScopeTargets.Open).Single();
        scope.AssemblySha256.Should().Be(sent.Grant.AssemblySha256).And.NotBeEmpty();
        scope.BindingId.Should().Be(sent.BindingId);
        scope.PluginTypeId.Should().Be(ScopeRig.TypeId);
        scope.ReplicaId.Should().Be(rig.Replica.ReplicaId);
    }

    [Fact]
    public async Task A_call_without_a_deadline_ends_only_with_its_token_or_with_the_scope()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var scope = await rig.OpenAsync();
        using var cancel = new CancellationTokenSource();
        var cancelled = ParkAsync(scope, cancellationToken: cancel.Token);
        var lost = ParkAsync(scope);
        await rig.Pool.WaitForParkedAsync(2).WaitAsync(HangGuard);

        rig.Time.Advance(PoolDeadlines.Call * 2);

        cancelled.IsCompleted.Should().BeFalse();
        lost.IsCompleted.Should().BeFalse();
        rig.Calls.OptionsOf(FakePool.ParkTarget).Should().OnlyContain(options => options.Deadline == null);

        await cancel.CancelAsync();
        await cancelled.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        lost.IsCompleted.Should().BeFalse();

        await rig.LosePoolAsync();
        var failure = await lost.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_type_scope_never_receives_connection_ownership()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var fakes = PoolHostFakes.Create();
        fakes.Host.Has<IPluginConnectionOwnership>().Returns(true);
        fakes.Host.Has<IDeviceReadAccess>().Returns(true);
        var request = rig.RequestFor(fakes.Host);

        var scope = await rig.OpenAsync(request);

        var grant = rig.Calls.RequestsTo<OpenScopeRequest>(ScopeTargets.Open).Single().Grant;
        grant.Facades.Should().Equal(HostFacades.DevicesRead);
        var acquire = () => rig.HostCallAsync(LeaseTargets.Acquire, new LeaseAcquireRequest(request.SubjectId, "r"), PoolLeaseJson.Default.LeaseAcquireRequest, scope.BindingId);
        var refused = await acquire.Should().ThrowAsync<PoolCallException>();
        refused.Which.Code.Should().Be(HostFaultCodes.FacadeNotGranted);
    }

    [Fact]
    public async Task A_scope_without_an_egress_gate_gets_no_proxy_credentials()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);

        var scope = await rig.OpenAsync();

        (rig.Calls.RequestsTo<OpenScopeRequest>(ScopeTargets.Open).Single().Grant.Egress is null).Should().BeTrue();
    }

    [Fact]
    public async Task A_scope_with_http_outbound_in_a_pool_that_connects_from_outside_is_refused_while_no_proxy_address_is_configured()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);
        var subjectId = Guid.NewGuid();
        var fakes = PoolHostFakes.Create();
        fakes.Host.TryGet<PluginEgressGate>().Returns(NewGate(subjectId));

        var open = () => rig.OpenAsync(rig.RequestFor(fakes.Host, subjectId: subjectId));

        var refused = (await open.Should().ThrowAsync<PooledPluginCallException>()).Which;
        refused.Code.Should().Be(PooledCallFailures.EgressProxyNotConfigured);
        refused.Message.Should().Contain($"'{ScopeRig.TypeId}'").And.Contain($"'{SecondPool}'").And.Contain("Plugins:Pools:EgressProxy");
        rig.Parts.Grants.Count.Should().Be(0);
        rig.Opened.Count.Should().Be(0);
        rig.Scopes.OpenAssemblyPaths().Should().BeEmpty();
    }

    [Fact]
    public async Task A_scope_with_an_egress_gate_gets_a_grant_of_its_own_that_ends_with_it()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting, egressSection: PooledEgressParts.AdvertisedSection());
        var subjectId = Guid.NewGuid();
        var fakes = PoolHostFakes.Create();
        fakes.Host.TryGet<PluginEgressGate>().Returns(NewGate(subjectId));
        var scope = await rig.OpenAsync(rig.RequestFor(fakes.Host, subjectId: subjectId));
        var settings = rig.Calls.RequestsTo<OpenScopeRequest>(ScopeTargets.Open).Single().Grant.Egress!;
        PoolEgressGrant? Authenticate() => rig.Parts.Grants.Authenticate(PoolEgressListener.Network, Encoding.UTF8.GetBytes(settings.Username), Encoding.UTF8.GetBytes(settings.Password));
        try
        {
            (Authenticate() is not null).Should().BeTrue("the running instance's credentials authenticate");
            settings.Username.Should().Be(subjectId.ToString("N"));
        }
        finally
        {
            await ScopeRig.CloseAsync(scope);
        }

        (Authenticate() is null).Should().BeTrue("the credentials are refused once the scope is closed");
    }

    [Fact]
    public async Task Host_services_that_throw_while_the_grant_is_built_leave_no_binding_and_no_egress_grant()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting, egressSection: PooledEgressParts.AdvertisedSection());
        var subjectId = Guid.NewGuid();
        var fakes = PoolHostFakes.Create();
        fakes.Host.TryGet<PluginEgressGate>().Returns(NewGate(subjectId));
        fakes.Host.GrantedPermissions.Returns(_ => ThrowingPermissions());

        var open = () => rig.OpenAsync(rig.RequestFor(fakes.Host, subjectId: subjectId));

        await open.Should().ThrowAsync<InvalidOperationException>();
        rig.Parts.Grants.Count.Should().Be(0);
        rig.Opened.Count.Should().Be(0);
        rig.Closed.Should().BeEmpty();
        rig.Calls.CountOf(ScopeTargets.Open).Should().Be(0);
        rig.Calls.CountOf(ScopeTargets.Close).Should().Be(0);
    }

    [Fact]
    public async Task A_cancelled_open_does_not_wait_for_the_close()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnOpen = async (_, cancellationToken) =>
        {
            opening.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        rig.OnClose = async (_, cancellationToken) =>
        {
            closeParked.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        using var cancel = new CancellationTokenSource();
        var open = rig.Scopes.OpenAsync(rig.RequestFor(), cancel.Token);
        await opening.Task.WaitAsync(HangGuard);

        await cancel.CancelAsync();

        await open.Awaiting(task => task.WaitAsync(HangGuard)).Should().ThrowAsync<OperationCanceledException>();
        await closeParked.Task.WaitAsync(HangGuard);
        rig.Bindings.Find(rig.Opened.Single().BindingId, rig.Replica.ReplicaId).Should().BeNull();
    }

    [Fact]
    public async Task Disposing_a_scope_closes_it_in_the_pool_and_runs_its_cleanups_once()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var scope = await rig.OpenAsync();

        await ScopeRig.CloseAsync(scope);
        await ScopeRig.CloseAsync(scope);

        rig.Closed.Should().ContainSingle(closed => closed.BindingId == scope.BindingId);
        rig.Cleanup.Calls.Should().ContainSingle(binding => binding.BindingId == scope.BindingId);
        rig.Bindings.Find(scope.BindingId, rig.Replica.ReplicaId).Should().BeNull();
        scope.Ended.IsCancellationRequested.Should().BeTrue();
        rig.Calls.OptionsOf(ScopeTargets.Close).Should().ContainSingle().Which.Should().Match<PoolCallOptions>(options =>
            options.Deadline == PoolDeadlines.Call && options.Class == PoolCallClass.Normal && options.Owner == null);
    }

    [Fact]
    public async Task Disposing_a_scope_whose_close_fails_still_unbinds()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var scope = await rig.OpenAsync();
        rig.FailClose = true;

        var dispose = () => ScopeRig.CloseAsync(scope);

        await dispose.Should().NotThrowAsync();
        rig.Bindings.Find(scope.BindingId, rig.Replica.ReplicaId).Should().BeNull();
        rig.Cleanup.Calls.Should().ContainSingle(binding => binding.BindingId == scope.BindingId);
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(scope.BindingId.ToString("N")));
    }

    [Fact]
    public async Task A_close_that_fails_with_an_exception_that_is_not_a_pool_failure_is_logged_and_not_thrown()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var scope = await rig.OpenAsync();
        rig.CallFault = target => target == ScopeTargets.Close ? new InvalidOperationException("the caller broke") : null;

        var dispose = () => ScopeRig.CloseAsync(scope);

        await dispose.Should().NotThrowAsync();
        rig.Bindings.Find(scope.BindingId, rig.Replica.ReplicaId).Should().BeNull();
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(nameof(InvalidOperationException)));
    }

    [Fact]
    public async Task Scope_open_and_close_are_not_urgent_calls()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var urgent = Enumerable.Range(0, PoolCallLimits.MaxUrgentOutstanding)
            .Select(_ => rig.Replica.Caller.CallAsync(
                FakePool.ParkTarget,
                new PoolEmpty(),
                PoolProtocolJson.Default.PoolEmpty,
                PoolProtocolJson.Default.PoolEmpty,
                new PoolCallOptions(Class: PoolCallClass.Urgent),
                CancellationToken.None))
            .ToList();
        await rig.Pool.WaitForParkedAsync(PoolCallLimits.MaxUrgentOutstanding).WaitAsync(HangGuard);

        var scope = await rig.OpenAsync();
        await ScopeRig.CloseAsync(scope);

        rig.Calls.ClassOf(ScopeTargets.Open).Should().Equal(PoolCallClass.Normal);
        rig.Calls.ClassOf(ScopeTargets.Close).Should().Equal(PoolCallClass.Normal);
        rig.Pool.ReleaseParked(PoolCallLimits.MaxUrgentOutstanding);
        await Task.WhenAll(urgent).WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Releasing_a_type_sends_the_release_to_the_published_replica_and_does_nothing_without_one()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);

        await rig.Scopes.ReleaseTypeAsync(ScopeRig.TypeId, CancellationToken.None).WaitAsync(HangGuard);

        rig.Released.Should().ContainSingle().Which.PluginTypeId.Should().Be(ScopeRig.TypeId);
        rig.Calls.OptionsOf(ScopeTargets.Release).Should().ContainSingle().Which.Should().Match<PoolCallOptions>(options =>
            options.Deadline == PoolDeadlines.Call && options.Class == PoolCallClass.Normal && options.Owner == null);

        await rig.LosePoolAsync();
        await rig.Scopes.ReleaseTypeAsync(ScopeRig.TypeId, CancellationToken.None).WaitAsync(HangGuard);

        rig.Calls.CountOf(ScopeTargets.Release).Should().Be(1);
    }

    [Fact]
    public async Task A_release_that_fails_is_logged_and_not_thrown()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        rig.FailRelease = true;

        var release = () => rig.Scopes.ReleaseTypeAsync(ScopeRig.TypeId, CancellationToken.None).WaitAsync(HangGuard);

        await release.Should().NotThrowAsync();
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(ScopeRig.TypeId) && entry.Message.Contains("'default'"));
    }

    private const string SecondPool = "second";

    [Fact]
    public async Task A_scope_of_a_type_assigned_to_the_second_pool_is_opened_on_its_replica_and_its_calls_reach_that_session_only()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);

        var scope = await rig.OpenAsync();
        await EchoAsync(scope);

        scope.PoolId.Should().Be(SecondPool);
        scope.ReplicaId.Should().Be(second.Replica.ReplicaId);
        rig.OpenedIn.Should().ContainSingle().Which.PoolId.Should().Be(SecondPool);
        rig.Reached.Should().ContainSingle().Which.Pool.Should().Be(ScopeRig.ExtraPoolNumber);
        second.Calls.CountOf(ScopeRig.EchoTarget).Should().Be(1);
        rig.Calls.CountOf(ScopeRig.EchoTarget).Should().Be(0);
        rig.Calls.CountOf(ScopeTargets.Open).Should().Be(0);
    }

    [Fact]
    public async Task The_grant_of_an_open_in_a_pool_that_connects_from_outside_carries_the_digest_and_the_entry_within_the_build_while_the_scope_is_held_under_the_backends_path()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);
        var request = rig.RequestFor();

        await rig.OpenAsync(request);

        rig.Opened.Count.Should().Be(1);
        var grant = rig.Opened.Single().Grant;
        grant.AssemblyPath.Should().Be(FakeFileLists.EntryInBuild);
        grant.FilesDigest.Should().Be(FakeFileLists.Digest);
        rig.Scopes.OpenAssemblyPaths().Should().ContainSingle().Which.Should().Be(request.AssemblyPath);
    }

    [Fact]
    public async Task The_grant_of_an_open_in_the_default_pool_carries_the_backends_path_and_no_digest()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Launched);
        var request = rig.RequestFor();

        await rig.OpenAsync(request);

        rig.Opened.Count.Should().Be(1);
        var grant = rig.Opened.Single().Grant;
        grant.AssemblyPath.Should().Be(request.AssemblyPath);
        grant.FilesDigest.Should().BeNull();
        rig.FileLists.Calls.Should().Be(0);
        rig.Scopes.OpenAssemblyPaths().Should().ContainSingle().Which.Should().Be(request.AssemblyPath);
    }

    [Fact]
    public async Task An_open_whose_build_cannot_be_listed_opens_no_binding_and_no_egress()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);
        rig.FileLists.Fail(new PluginFilesUnreadableException("The file 'bin/Verified.dll' of the plugin build cannot be read."));

        var subjectId = Guid.NewGuid();
        var fakes = PoolHostFakes.Create();
        fakes.Host.TryGet<PluginEgressGate>().Returns(NewGate(subjectId));

        var open = () => rig.OpenAsync(rig.RequestFor(fakes.Host, subjectId: subjectId));

        (await open.Should().ThrowAsync<PluginFilesUnreadableException>()).Which.Message.Should().Contain("bin/Verified.dll");
        rig.Parts.Grants.Count.Should().Be(0);
        rig.Opened.Count.Should().Be(0);
        second.Calls.CountOf(ScopeTargets.Open).Should().Be(0);
        rig.Scopes.OpenAssemblyPaths().Should().BeEmpty();
        rig.Cleanup.Calls.Should().BeEmpty("no binding was made, so none was unbound");
    }

    [Fact]
    public async Task A_scope_of_a_type_without_an_assignment_is_opened_in_the_default_pool_while_another_pool_is_published()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();

        var scope = await rig.OpenAsync();
        await EchoAsync(scope);

        scope.PoolId.Should().Be(PoolIds.Default);
        scope.ReplicaId.Should().Be(rig.Replica.ReplicaId);
        rig.Calls.CountOf(ScopeRig.EchoTarget).Should().Be(1);
        second.Calls.CountOf(ScopeTargets.Open).Should().Be(0);
    }

    [Fact]
    public async Task Ending_the_misplaced_scopes_closes_a_scope_of_a_type_that_moved_and_releases_the_type_in_its_old_pool_after_the_close()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        var scope = await rig.OpenAsync();
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);

        var ended = await rig.Scopes.EndMisplacedAsync(CancellationToken.None).WaitAsync(HangGuard);

        ended.Should().Be(1);
        scope.Ended.IsCancellationRequested.Should().BeTrue();
        rig.Closed.Should().ContainSingle().Which.BindingId.Should().Be(scope.BindingId);
        rig.ReleasedIn.Should().ContainSingle().Which.PoolId.Should().Be(PoolIds.Default);
        rig.Calls.Targets.Should().ContainInOrder(ScopeTargets.Close, ScopeTargets.Release);
        second.Calls.CountOf(ScopeTargets.Release).Should().Be(0);
    }

    [Fact]
    public async Task Ending_the_misplaced_scopes_leaves_a_scope_that_runs_in_its_assigned_pool()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);
        var scope = await rig.OpenAsync();

        var ended = await rig.Scopes.EndMisplacedAsync(CancellationToken.None).WaitAsync(HangGuard);

        ended.Should().Be(0);
        scope.Ended.IsCancellationRequested.Should().BeFalse();
        rig.Closed.Should().BeEmpty();
        rig.ReleasedIn.Should().BeEmpty();
    }

    [Fact]
    public async Task Two_misplaced_scopes_of_one_type_in_one_pool_send_one_release()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        await rig.OpenAsync();
        await rig.OpenAsync();
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);

        var ended = await rig.Scopes.EndMisplacedAsync(CancellationToken.None).WaitAsync(HangGuard);

        ended.Should().Be(2);
        rig.Closed.Should().HaveCount(2);
        rig.ReleasedIn.Should().ContainSingle().Which.PoolId.Should().Be(PoolIds.Default);
    }

    [Fact]
    public async Task A_scope_open_that_read_the_old_assignment_and_finishes_after_the_assignment_changed_ends_up_in_the_assigned_pool()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnOpen = (_, token) => rig.Opened.Count == 1 ? gate.Task.WaitAsync(HangGuard, token) : Task.CompletedTask;

        var opening = rig.Scopes.OpenAsync(rig.RequestFor(), CancellationToken.None);
        await rig.WaitForOpenedAsync(1);
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);
        gate.SetResult();
        var scope = await opening.WaitAsync(HangGuard);

        scope.PoolId.Should().Be(SecondPool);
        rig.OpenedIn.Select(entry => entry.PoolId).Should().Equal(PoolIds.Default, SecondPool);
        rig.Closed.Should().ContainSingle("the scope that opened in the old pool was closed");
        await scope.DisposeAsync();
    }

    [Fact]
    public async Task Interleaving_a_scope_open_in_flight_against_EndMisplacedAsync_ends_up_in_the_assigned_pool_when_the_walk_runs_while_the_pool_holds_the_open()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnOpen = (_, token) => rig.Opened.Count == 1 ? gate.Task.WaitAsync(HangGuard, token) : Task.CompletedTask;
        var opening = rig.Scopes.OpenAsync(rig.RequestFor(), CancellationToken.None);
        await rig.WaitForOpenedAsync(1);
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);

        var ended = await rig.Scopes.EndMisplacedAsync(CancellationToken.None).WaitAsync(HangGuard);
        gate.SetResult();
        var scope = await opening.WaitAsync(HangGuard);

        ended.Should().Be(0, "the scope did not exist yet when the walk ran");
        scope.PoolId.Should().Be(SecondPool);
        scope.Ended.IsCancellationRequested.Should().BeFalse();
        rig.ReleasedIn.Should().ContainSingle().Which.PoolId.Should().Be(PoolIds.Default, "the pool the scope left received the release");
        second.Calls.CountOf(ScopeTargets.Release).Should().Be(0, "the assigned pool received none");
        await scope.DisposeAsync();
    }

    [Fact]
    public async Task Interleaving_a_scope_open_against_EndMisplacedAsync_ends_up_in_the_assigned_pool_when_the_walk_runs_between_the_scope_and_its_check()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        var hold = rig.Assignments.HoldNextRead(ScopeRig.TypeId, () => rig.Scopes.OpenAsync(rig.RequestFor(), CancellationToken.None));
        rig.OnOpen = (_, _) =>
        {
            hold.Arm();
            return Task.CompletedTask;
        };
        var opening = hold.Start();
        await hold.Reached;
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);

        var ended = await rig.Scopes.EndMisplacedAsync(CancellationToken.None).WaitAsync(HangGuard);
        hold.Release();
        var scope = await opening.WaitAsync(HangGuard);

        ended.Should().Be(1, "the scope existed in the old pool when the walk ran");
        scope.PoolId.Should().Be(SecondPool);
        scope.Ended.IsCancellationRequested.Should().BeFalse();
        rig.OpenedIn.Select(entry => entry.PoolId).Should().Equal(PoolIds.Default, SecondPool);
        await scope.DisposeAsync();
    }

    [Fact]
    public async Task Interleaving_EndMisplacedAsync_against_the_holders_dispose_closes_once_and_throws_nothing_when_the_holder_disposes_while_the_walk_waits_for_the_close()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnClose = (_, token) =>
        {
            closeEntered.TrySetResult();
            return closeGate.Task.WaitAsync(HangGuard, token);
        };
        var scope = await rig.OpenAsync();
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);

        var walking = rig.Scopes.EndMisplacedAsync(CancellationToken.None);
        await closeEntered.Task.WaitAsync(HangGuard);
        var holderDispose = () => scope.DisposeAsync().AsTask().WaitAsync(HangGuard);
        await holderDispose.Should().NotThrowAsync();
        closeGate.SetResult();
        var ended = await walking.WaitAsync(HangGuard);

        ended.Should().Be(1);
        rig.Closed.Should().ContainSingle();
        rig.Calls.Targets.Should().ContainInOrder(ScopeTargets.Close, ScopeTargets.Release);
    }

    [Fact]
    public async Task Interleaving_EndMisplacedAsync_against_the_holders_dispose_closes_once_and_releases_after_the_close_when_the_walk_runs_while_the_holders_close_is_in_flight()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnClose = (_, token) =>
        {
            closeEntered.TrySetResult();
            return closeGate.Task.WaitAsync(HangGuard, token);
        };
        var scope = await rig.OpenAsync();
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);
        var holderDispose = scope.DisposeAsync().AsTask();
        await closeEntered.Task.WaitAsync(HangGuard);

        var walking = rig.Scopes.EndMisplacedAsync(CancellationToken.None);
        walking.IsCompleted.Should().BeFalse("the release waits for the close that is in flight");
        rig.Calls.CountOf(ScopeTargets.Release).Should().Be(0);
        closeGate.SetResult();
        await holderDispose.WaitAsync(HangGuard);
        await walking.WaitAsync(HangGuard);

        rig.Closed.Should().ContainSingle();
        rig.Calls.Targets.Should().ContainInOrder(ScopeTargets.Close, ScopeTargets.Release);
    }

    [Fact]
    public async Task A_failed_release_after_a_re_open_does_not_fail_the_open()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        await second.PublishAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnOpen = (_, token) => rig.Opened.Count == 1 ? gate.Task.WaitAsync(HangGuard, token) : Task.CompletedTask;
        rig.FailRelease = true;
        var opening = rig.Scopes.OpenAsync(rig.RequestFor(), CancellationToken.None);
        await rig.WaitForOpenedAsync(1);
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);
        gate.SetResult();

        var scope = await opening.WaitAsync(HangGuard);

        scope.PoolId.Should().Be(SecondPool);
        rig.ReleasedIn.Should().ContainSingle().Which.PoolId.Should().Be(PoolIds.Default);
        rig.Logs.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(ScopeRig.TypeId) && entry.Message.Contains("'default'"));
        await scope.DisposeAsync();
    }

    [Fact]
    public async Task An_open_for_a_pool_that_connects_from_outside_and_is_not_connected_fails_at_once_naming_the_pool_and_creates_no_timer()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        rig.AddPool(SecondPool);
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);
        var timersBefore = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => rig.Scopes.OpenAsync(rig.RequestFor(), CancellationToken.None).WaitAsync(HangGuard));

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Message.Should().Contain($"'{SecondPool}'").And.Contain("not connected");
        PooledCallFailures.MetNoPool(failure).Should().BeTrue();
        rig.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(timersBefore);
        rig.ScopeWaits.Waits.Should().Be(0);
        rig.Opened.Count.Should().Be(0);
    }

    [Fact]
    public async Task An_open_for_the_default_pool_that_connects_and_is_not_connected_fails_at_once_naming_the_pool_and_creates_no_timer()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        await rig.LosePoolAsync();
        var timersBefore = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => rig.Scopes.OpenAsync(rig.RequestFor(), CancellationToken.None).WaitAsync(HangGuard));

        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.Message.Should().Contain($"'{PoolIds.Default}'").And.Contain("not connected");
        PooledCallFailures.MetNoPool(failure).Should().BeTrue();
        rig.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(timersBefore);
        rig.ScopeWaits.Waits.Should().Be(0);
        rig.Opened.Count.Should().Be(0);
    }

    [Fact]
    public async Task An_open_for_a_pool_that_connects_from_outside_runs_in_it_once_it_is_published()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var second = rig.AddPool(SecondPool);
        rig.Assignments.Assign(ScopeRig.TypeId, SecondPool);
        await Assert.ThrowsAsync<PooledPluginCallException>(() => rig.Scopes.OpenAsync(rig.RequestFor(), CancellationToken.None).WaitAsync(HangGuard));
        await second.PublishAsync();

        var scope = await rig.Scopes.OpenAsync(rig.RequestFor(), CancellationToken.None).WaitAsync(HangGuard);

        scope.PoolId.Should().Be(SecondPool);
        await scope.DisposeAsync();
    }

    [Fact]
    public async Task An_open_for_the_default_pool_still_waits_under_the_caller_s_token()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Launched);
        await rig.LoseReplicaAsync();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1).WaitAsync(HangGuard);

        var opening = rig.Scopes.OpenAsync(rig.RequestFor(), CancellationToken.None);
        await rig.ScopeWaits.WaitedAsync(1);
        rig.Time.Advance(PooledPlugin.PoolComesUp * 2);
        opening.IsCompleted.Should().BeFalse("the default pool's wait has no bound of its own");
        await rig.PublishAsync(2);

        var scope = await opening.WaitAsync(HangGuard);
        scope.PoolId.Should().Be(PoolIds.Default);
        await scope.DisposeAsync();
    }

    [Fact]
    public async Task An_open_for_the_default_pool_cancelled_by_its_caller_ends_as_a_cancellation()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Launched);
        await rig.LoseReplicaAsync();
        await rig.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1).WaitAsync(HangGuard);
        using var cancel = new CancellationTokenSource();

        var opening = rig.Scopes.OpenAsync(rig.RequestFor(), cancel.Token);
        await rig.ScopeWaits.WaitedAsync(1);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(HangGuard));
    }
}
