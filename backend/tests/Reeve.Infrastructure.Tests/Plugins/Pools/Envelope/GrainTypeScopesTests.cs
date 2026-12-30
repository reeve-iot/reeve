using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class GrainTypeScopesTests : IAsyncLifetime
{
    private const string TypeId = "fixture.plugin";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);

    private readonly RecordingScopeHost scopeHost = new();
    private readonly IPooledTypeJudge judge = Substitute.For<IPooledTypeJudge>();
    private readonly PooledBindings bindings = new();
    private readonly List<string> files = [];

    private EnvelopeCluster cluster = null!;
    private IClusterClient client = null!;

    public async ValueTask InitializeAsync()
    {
        cluster = await EnvelopeCluster.StartAsync(_ => { }, _ => { }, scopes: scopeHost);
        client = await cluster.ClientAsync();
        scopeHost.AnswerDescribeWith(JsonSerializer.SerializeToUtf8Bytes(Described(), PoolPluginJson.Default.PluginTypeDescriptor));
    }

    public async ValueTask DisposeAsync()
    {
        await cluster.DisposeAsync();
        foreach (var file in files)
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task The_first_scope_of_a_build_asks_the_pool_to_describe_the_type_and_judges_it_and_the_next_does_not()
    {
        var scopes = Scopes();
        judge.Judge(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<PluginTypeDescriptor>()).Returns((PooledTypeRefusal?)null);
        var request = Request();

        await using var first = await scopes.OpenAsync(request, CancellationToken.None).WaitAsync(Guard);
        await using var second = await scopes.OpenAsync(request, CancellationToken.None).WaitAsync(Guard);

        scopeHost.Opened.Select(open => open.Describe).Should().Equal(true, false);
        judge.ReceivedWithAnyArgs(1).Judge(default!, default!, default!);
    }

    [Fact]
    public async Task A_description_the_judge_refuses_closes_the_scope_in_the_pool_unbinds_it_and_fails_as_a_verification()
    {
        var scopes = Scopes();
        var refusal = new PooledTypeRefusal(EnvelopeCluster.PoolId, TypeId, null, new PluginBuildRef.InDirectory("path"), PluginCallCodes.DeclarationMismatch, "the declaration differs");
        judge.Judge(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<PluginTypeDescriptor>()).Returns(refusal);
        var request = Request();

        var open = () => scopes.OpenAsync(request, CancellationToken.None).WaitAsync(Guard);

        (await open.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.DeclarationMismatch);
        scopeHost.Closed.Should().ContainSingle();
        bindings.Find(scopeHost.Closed.Single()).Should().BeNull();
    }

    [Fact]
    public async Task A_description_the_judge_refused_before_is_asked_for_again_on_the_next_scope()
    {
        var scopes = Scopes();
        var refusal = new PooledTypeRefusal(EnvelopeCluster.PoolId, TypeId, null, new PluginBuildRef.InDirectory("path"), PluginCallCodes.DeclarationMismatch, "the declaration differs");
        judge.Judge(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<PluginTypeDescriptor>()).Returns(refusal);
        var request = Request();
        _ = await Assert.ThrowsAsync<PooledPluginCallException>(() => scopes.OpenAsync(request, CancellationToken.None));

        _ = await Assert.ThrowsAsync<PooledPluginCallException>(() => scopes.OpenAsync(request, CancellationToken.None));

        scopeHost.Opened.Select(open => open.Describe).Should().Equal(true, true);
    }

    [Fact]
    public async Task A_pool_that_cannot_load_the_type_is_judged_a_refusal_of_the_build_and_leaves_nothing_bound()
    {
        var scopes = Scopes();
        scopeHost.RefuseWith(new PoolCallException(PluginCallCodes.AssemblyNotLoadable, "the build does not load"));
        judge.Refuse(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<DescribeRefusal>())
            .Returns(new PooledTypeRefusal(EnvelopeCluster.PoolId, TypeId, null, new PluginBuildRef.InDirectory("path"), PluginCallCodes.AssemblyNotLoadable, "the build does not load"));
        var request = Request();

        var open = () => scopes.OpenAsync(request, CancellationToken.None).WaitAsync(Guard);

        (await open.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        judge.Received(1).Refuse(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Is<DescribeRefusal>(refusal => refusal.Code == PluginCallCodes.AssemblyNotLoadable));
        scopeHost.Closed.Should().BeEmpty("a refused open left nothing open in the pool");
    }

    [Fact]
    public async Task An_open_refused_for_the_python_of_the_pool_is_no_verdict_on_the_build()
    {
        var scopes = Scopes();
        scopeHost.RefuseWith(new PoolCallException(PluginCallCodes.PythonUnfit, "The pool has no Python."));
        var request = Request();

        var open = () => scopes.OpenAsync(request, CancellationToken.None).WaitAsync(Guard);

        var refused = (await open.Should().ThrowAsync<PooledPluginCallException>()).Which;
        refused.Code.Should().Be(PluginCallCodes.PythonUnfit);
        refused.Message.Should().Be("The pool has no Python.");
        judge.DidNotReceiveWithAnyArgs().Refuse(default!, default!, default!);
    }

    [Fact]
    public async Task A_build_refusal_while_the_pool_runs_two_builds_is_no_verdict_and_judges_nothing()
    {
        var scopes = Scopes();
        judge.IsBetweenBuilds(EnvelopeCluster.PoolId).Returns(true);
        scopeHost.RefuseWith(new PoolCallException(PluginCallCodes.AssemblyNotLoadable, "the build does not load"));
        var request = Request();

        var open = () => scopes.OpenAsync(request, CancellationToken.None).WaitAsync(Guard);

        var failure = (await open.Should().ThrowAsync<PooledPluginCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        failure.IsVerificationVerdict.Should().BeFalse();
        failure.Message.Should().Contain("runs a build other than this replica's").And.Contain("next ensure repeats it").And.NotContain("Reinstall");
        judge.DidNotReceiveWithAnyArgs().Refuse(default!, default!, default!);
    }

    [Fact]
    public async Task An_open_the_pool_refuses_for_another_reason_unbinds_the_scope_and_raises_the_pools_code_without_a_remote_close()
    {
        var scopes = Scopes();
        scopeHost.RefuseWith(new PoolCallException(PluginCallCodes.PluginArgumentInvalid, "not a scope"));
        var request = Request();

        var open = () => scopes.OpenAsync(request, CancellationToken.None).WaitAsync(Guard);

        (await open.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.PluginArgumentInvalid);
        scopeHost.Closed.Should().BeEmpty();
        judge.DidNotReceiveWithAnyArgs().Refuse(default!, default!, default!);
    }

    [Fact]
    public async Task A_pool_this_replica_has_no_connected_client_for_fails_before_anything_is_bound_or_sent()
    {
        var clients = Substitute.For<IPoolClients>();
        clients.For(EnvelopeCluster.PoolId).Returns(new PoolClientResult.NotConnected("no gateway"));
        var scopes = Scopes(clients);
        var request = Request();

        var open = () => scopes.OpenAsync(request, CancellationToken.None);

        (await open.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        scopeHost.Opened.Should().BeEmpty();
    }

    [Fact]
    public async Task An_open_that_the_caller_gave_up_on_is_closed_in_the_pool_by_its_own_binding()
    {
        var scopes = Scopes();
        var release = new TaskCompletionSource();
        scopeHost.HoldOpensUntil(release.Task);
        using var giveUp = new CancellationTokenSource();
        var request = Request();

        var open = scopes.OpenAsync(request, giveUp.Token);
        await scopeHost.OpenedAsync(open).WaitAsync(Guard);
        await giveUp.CancelAsync();
        var raised = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open.WaitAsync(Guard));
        await scopeHost.ClosedAsync().WaitAsync(Guard);
        release.SetResult();
        await scopeHost.ClosedAsync().WaitAsync(Guard);

        var binding = JsonSerializer.Deserialize(scopeHost.Opened.Single().Opening, PoolPluginJson.Default.OpenScopeRequest)!.BindingId;
        raised.Should().NotBeNull();
        scopeHost.Closed.Should().OnlyContain(closed => closed == binding).And.HaveCount(2, "the close that met the open in flight, and the close of the guard when the open finished");
        scopeHost.Events.Should().Equal("closed:" + binding.ToString("N"), "opened", "closed:" + binding.ToString("N"));
    }

    [Fact]
    public async Task Scopes_of_one_subject_that_open_at_the_same_time_do_not_interfere()
    {
        var scopes = Scopes();
        judge.Judge(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<PluginTypeDescriptor>()).Returns((PooledTypeRefusal?)null);
        var release = new TaskCompletionSource();
        scopeHost.HoldOpensUntil(release.Task);
        var subject = Guid.NewGuid();
        var one = scopes.OpenAsync(Request(subject), CancellationToken.None);
        var other = scopes.OpenAsync(Request(subject), CancellationToken.None);
        await scopeHost.OpenedAsync(one, other).WaitAsync(Guard);
        release.SetResult();

        await using var first = await one.WaitAsync(Guard);
        await using var second = await other.WaitAsync(Guard);
        await first.DisposeAsync();

        scopeHost.Closed.Should().ContainSingle().Which.Should().Be(first.BindingId);
        second.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task A_scope_answers_open_while_its_grain_holds_it_and_not_open_once_the_pool_dropped_it()
    {
        var scopes = Scopes();
        judge.Judge(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<PluginTypeDescriptor>()).Returns((PooledTypeRefusal?)null);
        await using var scope = await scopes.OpenAsync(Request(), CancellationToken.None).WaitAsync(Guard);

        var whileHeld = await scope.ProbeAsync(CancellationToken.None).WaitAsync(Guard);
        await client.GetGrain<ITypeScopeGrain>(ScopeKeys.Of(TypeId, scope.BindingId)).Close(scope.BindingId).WaitAsync(Guard);
        var afterDropped = await scope.ProbeAsync(CancellationToken.None).WaitAsync(Guard);

        whileHeld.Should().Be(ScopeState.Open);
        afterDropped.Should().Be(ScopeState.Gone, "the grain no longer holds the binding, as after a lost activation");
    }

    [Fact]
    public async Task A_scope_that_ended_by_itself_is_gone()
    {
        var scopes = Scopes();
        judge.Judge(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<PluginTypeDescriptor>()).Returns((PooledTypeRefusal?)null);
        await using var scope = await scopes.OpenAsync(Request(), CancellationToken.None).WaitAsync(Guard);

        await scopeHost.Ended.CancelAsync();
        await scopeHost.ClosedAsync().WaitAsync(Guard);

        (await scope.ProbeAsync(CancellationToken.None).WaitAsync(Guard)).Should().Be(ScopeState.Gone);
    }

    [Fact]
    public async Task An_activation_that_was_never_opened_answers_not_open_for_any_binding()
    {
        var grain = client.GetGrain<ITypeScopeGrain>(ScopeKeys.Of(TypeId, Guid.NewGuid()));

        (await grain.IsOpen(Guid.NewGuid()).WaitAsync(Guard)).Should().BeFalse();
    }

    [Fact]
    public async Task A_scope_whose_pool_client_is_not_connected_is_unreachable_and_not_gone()
    {
        var real = EnvelopeCluster.ClientsOf(client);
        var connected = true;
        var clients = Substitute.For<IPoolClients>();
        clients.For(Arg.Any<string>()).Returns(_ => connected ? real.For(EnvelopeCluster.PoolId) : new PoolClientResult.NotConnected("gone"));
        var scopes = Scopes(clients);
        judge.Judge(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<PluginTypeDescriptor>()).Returns((PooledTypeRefusal?)null);
        await using var scope = await scopes.OpenAsync(Request(), CancellationToken.None).WaitAsync(Guard);
        connected = false;

        (await scope.ProbeAsync(CancellationToken.None).WaitAsync(Guard)).Should().Be(ScopeState.Unreachable);
    }

    [Fact]
    public async Task A_scope_whose_backend_process_was_replaced_under_the_same_replica_id_is_closed_without_waiting_for_the_registration_to_expire()
    {
        var scopes = Scopes();
        judge.Judge(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<PluginTypeDescriptor>()).Returns((PooledTypeRefusal?)null);
        await using var scope = await scopes.OpenAsync(Request(), CancellationToken.None).WaitAsync(Guard);
        cluster.Runtime.Homes.Settle(new LiveReplicas(true, [new LiveReplica("replica-a", "incarnation-a", null, null!)]));

        cluster.Runtime.Homes.Settle(new LiveReplicas(true, [new LiveReplica("replica-a", "incarnation-b", null, null!)]));
        await scopeHost.ClosedAsync().WaitAsync(Guard);

        scopeHost.Closed.Should().Contain(scope.BindingId);
    }

    [Fact]
    public async Task A_scope_whose_home_answered_that_it_does_not_know_the_binding_is_closed_by_its_grain()
    {
        var scopes = Scopes();
        judge.Judge(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<PluginTypeDescriptor>()).Returns((PooledTypeRefusal?)null);
        await using var scope = await scopes.OpenAsync(Request(), CancellationToken.None).WaitAsync(Guard);

        cluster.Runtime.Homes.Refused(scope.BindingId);
        await scopeHost.ClosedAsync().WaitAsync(Guard);

        scopeHost.Closed.Should().Contain(scope.BindingId);
        (await scope.ProbeAsync(CancellationToken.None).WaitAsync(Guard)).Should().Be(ScopeState.Gone);
    }

    private GrainTypeScopes Scopes(IPoolClients? clients = null)
    {
        var assignments = new FixedPoolAssignments();
        assignments.Assign(TypeId, EnvelopeCluster.PoolId);
        return new(
            TestPluginBuilds.Over(InertFileLists.Instance, PooledFactories.Hashes),
            assignments,
            () => new GrainPoolCallers(clients ?? EnvelopeCluster.ClientsOf(client), bindings, "backend-test", TimeProvider.System),
            bindings,
            Reeve.Infrastructure.Tests.Plugins.Pools.Egress.PooledEgressParts.WithoutGates,
            Options.Create(new PluginsOptions()),
            judge,
            new PoolFailures(),
            "replica-a",
            "incarnation-a",
            NullLogger<GrainTypeScopes>.Instance);
    }

    private PooledScopeRequest Request(Guid? subject = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"flow-scope-{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(path, [1, 2, 3]);
        files.Add(path);
        return PooledFactories.ScopeRequest(TypeId, path, subject ?? Guid.NewGuid(), PoolHostFakes.Create().Host);
    }

    private static PluginTypeDescriptor Described() => new(TypeId, null, new PluginPartsDescriptor([], []));
}
