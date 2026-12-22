#pragma warning disable RWMACHINE001
using System.Collections.Immutable;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class GrainRunScopeBlockTests : IAsyncLifetime
{
    private const string TypeId = "fixture.plugin";
    private const string BlockTypeId = "fixture.block";
    private const string SecretInput = "Headers";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);

    private readonly RecordingScopeHost scopeHost = new();
    private readonly IPooledTypeJudge judge = Substitute.For<IPooledTypeJudge>();
    private readonly List<Backend> backends = [];
    private readonly List<string> files = [];
    private readonly List<WorkflowBlockFacadeScope> runs = [];
    private readonly RecordingScopeGrains recorded = new();
    private (Guid UserId, Guid ExecutionId) lastRun;

    private EnvelopeCluster cluster = null!;
    private IClusterClient client = null!;

    public async ValueTask InitializeAsync()
    {
        cluster = await EnvelopeCluster.StartAsync(_ => { }, RegisterBlock, scopes: scopeHost);
        client = await cluster.ClientAsync();
        scopeHost.AnswerDescribeWith(JsonSerializer.SerializeToUtf8Bytes(new PluginTypeDescriptor(TypeId, null, new PluginPartsDescriptor([], [], [])), PoolPluginJson.Default.PluginTypeDescriptor));
        judge.Judge(EnvelopeCluster.PoolId, Arg.Any<PooledTypeSource>(), Arg.Any<PluginTypeDescriptor>()).Returns((PooledTypeRefusal?)null);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var run in runs)
        {
            await run.DisposeAsync();
        }

        foreach (var backend in backends)
        {
            backend.Observer.Dispose();
        }

        await cluster.DisposeAsync();
        foreach (var file in files)
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_block_of_a_run_executes_in_the_pool_through_the_scope_grain_and_the_run_scope_is_opened_as_a_run_scope()
    {
        var backend = await BackendAsync("replica-a");

        var outputs = await ExecuteAsync(backend, plainText: "echo");

        outputs["Result"]!.ToString().Should().Be("plain:echo");
        recorded.Opened.Should().ContainSingle().Which.Kind.Should().Be(ScopeKind.Run);
        scopeHost.Opened.Should().ContainSingle();
    }

    [Fact]
    public async Task A_secret_input_of_a_block_is_revealed_by_the_replica_that_runs_the_workflow_even_when_another_replica_is_registered()
    {
        var other = await BackendAsync("replica-a");
        var running = await BackendAsync("replica-b");

        var outputs = await ExecuteAsync(running, plainText: "unused", secret: true);

        outputs["Result"]!.ToString().Should().Be("revealed-by-replica-b");
        running.Secrets.Asked.Should().Equal(SecretInput);
        other.Secrets.Asked.Should().BeEmpty("the binding of the run scope is homed at the replica that runs the workflow");
    }

    [Fact]
    public async Task A_script_host_call_of_a_block_is_served_by_the_replica_that_runs_the_workflow_as_the_runs_owner_and_execution()
    {
        var other = await BackendAsync("replica-a");
        var running = await BackendAsync("replica-b");

        var outputs = await ExecuteAsync(running, plainText: "script");

        outputs["Result"]!.ToString().Should().Be("home");
        running.Scripts.Created.Should().ContainSingle().Which.Should().Be((lastRun.UserId, lastRun.ExecutionId));
        await running.Scripts.Host.Received(1).GetHomeInfoAsync(Arg.Any<CancellationToken>());
        other.Scripts.Created.Should().BeEmpty("the binding of the run scope is homed at the replica that runs the workflow");
    }

    [Fact]
    public async Task A_run_scope_is_closed_in_the_pool_when_its_workflow_run_ends()
    {
        var backend = await BackendAsync("replica-a");
        var facadeScope = NewRun(backend);
        await ExecuteAsync(backend, plainText: "echo", facadeScope);

        await facadeScope.DisposeAsync();
        await scopeHost.ClosedAsync().WaitAsync(Guard);

        scopeHost.Closed.Should().ContainSingle().Which.Should().Be(recorded.Opened.Single().Binding);
    }

    [Fact]
    public async Task A_block_call_after_the_pool_closed_the_scope_behind_the_backends_back_fails_as_a_lost_pool_and_the_next_attempt_opens_a_new_scope()
    {
        var backend = await BackendAsync("replica-a");
        var facadeScope = NewRun(backend);
        await ExecuteAsync(backend, plainText: "first", facadeScope);
        var first = recorded.Opened.Single();
        await client.GetGrain<ITypeScopeGrain>(ScopeKeys.Of(TypeId, first.Binding)).Close(first.Binding).WaitAsync(Guard);

        var lost = () => ExecuteAsync(backend, plainText: "second", facadeScope);
        var again = await ExecuteAfterAsync(backend, facadeScope, lost);

        again["Result"]!.ToString().Should().Be("plain:third");
        recorded.Opened.Should().HaveCount(2);
        recorded.Opened[1].Binding.Should().NotBe(first.Binding);
    }

    [Fact]
    public async Task A_script_trigger_from_a_block_of_a_machine_run_carries_the_start_chain_newest_first()
    {
        var running = await BackendAsync("replica-a");
        var seen = CaptureTriggerChain(running);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await ExecuteAsync(running, plainText: "trigger", startChain: [first, second]);

        seen.Single().Should().Equal(second, first);
    }

    [Fact]
    public async Task A_script_trigger_from_a_block_of_a_one_x_run_carries_the_chain_of_the_calling_flow()
    {
        var running = await BackendAsync("replica-a");
        var seen = CaptureTriggerChain(running);
        var ambient = Guid.NewGuid();

        await ScriptHostServices.WithTriggerChainAsync(
            ImmutableStack.Create(ambient), () => ExecuteAsync(running, plainText: "trigger"));

        seen.Single().Should().Equal(ambient);
    }

    private static List<ImmutableStack<Guid>> CaptureTriggerChain(Backend backend)
    {
        var seen = new List<ImmutableStack<Guid>>();
        backend.Scripts.Host
            .TriggerWorkflowAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                seen.Add(ScriptHostServices.CurrentTriggerChain);
                return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
            });
        return seen;
    }

    private async Task<IReadOnlyDictionary<string, object?>> ExecuteAfterAsync(Backend backend, WorkflowBlockFacadeScope facadeScope, Func<Task<IReadOnlyDictionary<string, object?>>> lost)
    {
        var failure = await lost.Should().ThrowAsync<PooledBlockPoolLostException>();
        failure.Which.Should().BeAssignableTo<HttpRequestException>("a lost pool is the retryable failure of a node");
        return await ExecuteAsync(backend, plainText: "third", facadeScope);
    }

    private static void ReadyScopeHandlers(PoolHandlerRegistry handlers, Func<IPoolCaller> host) =>
        handlers.Handle(
            BlockTargets.Execute,
            PoolPluginJson.Default.BlockExecuteRequest,
            PoolPluginJson.Default.BlockExecuteResponse,
            async (request, context, cancellationToken) =>
            {
                var binding = Guid.ParseExact(context.Meta[PoolRequestMeta.Binding], "N");
                var subject = Guid.ParseExact(context.Meta[PoolRequestMeta.Subject], "N");
                var text = request.Inputs["Text"].GetString();
                var result = request.RevealHandle is { } handle
                    ? await Reveal(host(), binding, subject, handle, cancellationToken)
                    : text == "script" ? await ReadHome(host(), binding, subject, cancellationToken)
                    : text == "trigger" ? await Trigger(host(), binding, subject, cancellationToken) : "plain:" + text;
                return new BlockExecuteResponse(new Dictionary<string, JsonElement> { ["Result"] = JsonSerializer.SerializeToElement(result) });
            });

    private static async Task<string> ReadHome(IPoolCaller host, Guid binding, Guid subject, CancellationToken cancellationToken)
    {
        await host.CallAsync(
            ScriptHostTargets.HomeGet,
            new ScriptSubjectRequest(subject),
            PoolScriptJson.Default.ScriptSubjectRequest,
            PoolScriptJson.Default.ScriptValueResponse,
            new PoolCallOptions(Route: new PoolRoute.Binding(binding)),
            cancellationToken);
        return "home";
    }

    private static async Task<string> Trigger(IPoolCaller host, Guid binding, Guid subject, CancellationToken cancellationToken)
    {
        await host.CallAsync(
            ScriptHostTargets.WorkflowsTrigger,
            new ScriptTriggerRequest(subject, Guid.NewGuid(), null),
            PoolScriptJson.Default.ScriptTriggerRequest,
            PoolScriptJson.Default.ScriptTriggerResponse,
            new PoolCallOptions(Route: new PoolRoute.Binding(binding)),
            cancellationToken);
        return "triggered";
    }

    private static async Task<string> Reveal(IPoolCaller host, Guid binding, Guid subject, Guid handle, CancellationToken cancellationToken)
    {
        var answer = await host.CallAsync(
            BlockHostTargets.RevealSecret,
            new BlockSecretRevealRequest(subject, handle, SecretInput),
            PoolPluginJson.Default.BlockSecretRevealRequest,
            PoolPluginJson.Default.BlockSecretRevealResponse,
            new PoolCallOptions(Route: new PoolRoute.Binding(binding)),
            cancellationToken);
        return answer.Values!["Authorization"];
    }

    private void RegisterBlock(PoolHandlerRegistry handlers) => ReadyScopeHandlers(handlers, () => cluster.Host);

    private WorkflowBlockFacadeScope NewRun(Backend backend)
    {
        var runtime = new PooledBlockRuntime(backend.Scopes, backend.Bindings, backend.Handles, new TestClock(DateTimeOffset.UnixEpoch));
        var run = new WorkflowBlockFacadeScope(runtime, NullLogger<WorkflowBlockFacadeScope>.Instance);
        runs.Add(run);
        return run;
    }

    private async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(Backend backend, string plainText, WorkflowBlockFacadeScope? facadeScope = null, bool secret = false, IReadOnlyList<Guid>? startChain = null)
    {
        facadeScope ??= NewRun(backend);
        var path = Path.Combine(Path.GetTempPath(), $"run-scope-{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(path, [1, 2, 3]);
        files.Add(path);
        var owner = new PooledPartsOwner(TypeId, new Reeve.Infrastructure.Plugins.Builds.PluginBuildRef.InDirectory(path), "1.0.0", PluginManifestPermissions.Empty, PooledPartsRig.NoParts);
        var facade = PoolHostFakes.Create(disposable: true).Host;
        facade.GrantedPermissions.Returns(["devices.read", PluginPermissions.WorkflowsScriptHost]);
        var plugin = new PooledWorkflowBlockPlugin(owner, BlockTypeId, new HashSet<string>(secret ? [SecretInput] : [], StringComparer.Ordinal));
        lastRun = (Guid.NewGuid(), Guid.NewGuid());
        var context = new WorkflowBlockContext
        {
            ExecutionId = lastRun.ExecutionId,
            UserId = lastRun.UserId,
            NodeId = "n",
            Logger = NullLogger.Instance,
            Services = DenyAllBlockServiceProvider.Instance,
            HostServices = new PooledBlockHostServices(facadeScope, owner, facade),
            Types = new Dictionary<string, ClosedPortType>(),
            DeclaredOutputs = ["Result"],
            Secrets = backend.Secrets,
            StartChain = startChain,
        };
        var inputs = new Dictionary<string, object?> { ["Text"] = plainText };
        if (secret)
        {
            inputs[SecretInput] = new Dictionary<string, string> { ["Authorization"] = "stored" };
        }

        return await plugin.ExecuteAsync(inputs, context, CancellationToken.None).WaitAsync(Guard);
    }

    private async Task<Backend> BackendAsync(string replicaId)
    {
        var handles = new PooledHandles(new FakeTimeProvider(), NullLogger<PooledHandles>.Instance);
        var bindings = new PooledBindings([handles], NullLogger<PooledBindings>.Instance);
        var secrets = new RecordingSecrets(replicaId);
        var scripts = new RecordingScriptHosts();
        var hostEndpoints = new HostEndpoints(bindings, NullLogger<HostEndpoints>.Instance);
        var observer = new PoolHostObserver(
            PoolHostObservers.IdOf(replicaId, EnvelopeCluster.PoolId),
            [new BlockHostEndpoints(hostEndpoints, handles), new ScriptHostEndpoints(hostEndpoints, scripts, NullLogger<ScriptHostEndpoints>.Instance)],
            TimeProvider.System,
            NullLogger.Instance);
        var reference = client.CreateObjectReference<IPoolHostObserver>(observer);
        await client.GetGrain<IHostRegistryGrain>(EnvelopeCluster.PoolId).Register(new BackendRegistration(replicaId, null, reference)).WaitAsync(Guard);
        var assignments = new FixedPoolAssignments();
        assignments.Assign(TypeId, EnvelopeCluster.PoolId);
        var scopes = new GrainTypeScopes(
            TestPluginBuilds.Over(InertFileLists.Instance, PooledFactories.Hashes),
            assignments,
            () => new GrainPoolCallers(EnvelopeCluster.ClientsOf(client), bindings, TimeProvider.System, scopesOf: grains => recorded.Over(new ClusterClientScopeGrains(grains))),
            bindings,
            Reeve.Infrastructure.Tests.Plugins.Pools.Egress.PooledEgressParts.WithoutGates,
            Options.Create(new PluginsOptions()),
            judge,
            new PoolFailures(),
            replicaId,
            "incarnation-a",
            NullLogger<GrainTypeScopes>.Instance);
        var backend = new Backend(scopes, bindings, handles, observer, secrets, scripts);
        backends.Add(backend);
        return backend;
    }

    private sealed record Backend(GrainTypeScopes Scopes, PooledBindings Bindings, PooledHandles Handles, PoolHostObserver Observer, RecordingSecrets Secrets, RecordingScriptHosts Scripts);

    private sealed class RecordingSecrets(string replicaId) : IWorkflowBlockSecrets
    {
        public List<string> Asked { get; } = [];

        public ValueTask<IReadOnlyDictionary<string, string>> RevealAsync(string input, IReadOnlyDictionary<string, string> value, CancellationToken cancellationToken)
        {
            Asked.Add(input);
            return ValueTask.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["Authorization"] = "revealed-by-" + replicaId });
        }
    }

    private sealed class RecordingScopeGrains
    {
        private readonly Lock gate = new();
        private readonly List<ScopeOpen> opened = [];

        public IReadOnlyList<ScopeOpen> Opened
        {
            get
            {
                lock (gate)
                {
                    return [.. opened];
                }
            }
        }

        public IPoolScopeGrains Over(IPoolScopeGrains inner) => new Recording(this, inner);

        private sealed class Recording(RecordingScopeGrains owner, IPoolScopeGrains inner) : IPoolScopeGrains
        {
            public Task<CallResult> OpenAsync(string key, ScopeOpen open)
            {
                lock (owner.gate)
                {
                    owner.opened.Add(open);
                }

                return inner.OpenAsync(key, open);
            }

            public Task CloseAsync(string key, Guid binding) => inner.CloseAsync(key, binding);

            public Task<bool> IsOpenAsync(string key, Guid binding) => inner.IsOpenAsync(key, binding);
        }
    }
}
