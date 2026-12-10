using Reeve.PluginPackaging.Loading;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Authorization;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed partial class PooledBlockEngineRig : IAsyncDisposable
{
    public const string FixtureTypeId = "pool-fixture";
    public const string BlocksOnlyTypeId = "blocks-only";
    public const string InputNodeId = "__workflow_input__";

    public static readonly TimeSpan Guard = PoolHostContainer.Guard;

    private readonly string database = "pooled_block_engine_" + Guid.NewGuid().ToString("N");
    private readonly ServiceProvider runs;
    private readonly List<ProbeFile> probes = [];
    private readonly List<string> gates = [];
    private readonly List<IPluginHostServices> facades = [];
    private readonly Guid userId = Guid.NewGuid();

    private PooledBlockEngineRig(PoolHostContainer container, IReadOnlyList<PooledPartsOwner> owners, bool live)
    {
        Container = container;
        Owners = owners;
        Registry = new WorkflowBlockRegistry([Capture], [], NullLogger<WorkflowBlockRegistry>.Instance);
        Live = live ? new PooledLiveParts(container) : null;
        if (live)
        {
            GrantAuditToSubscribers();
        }

        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var facade = Host();
                lock (facades)
                {
                    facades.Add(facade);
                }

                return Task.FromResult(facade);
            });
        var systemUsers = Substitute.For<IPluginSystemUserResolver>();
        systemUsers.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database).ConfigureWarnings(IgnoreTransactions));
        services.AddWorkflowContextOver(database);
        services.AddSingleton(hostFactory);
        services.AddSingleton(systemUsers);
        services.AddSingleton(container.Services.GetRequiredService<PooledBlockRuntime>());
        services.AddWorkflowBlockFacadeScope();
        services.AddScoped<IWorkflowAuthorization>(_ => new ReeveWorkflowAuthorization(Substitute.For<IAuthorizationService>()));
        services.AddScoped<IWorkflowAuditSink>(_ => new ReeveWorkflowAuditSink(Substitute.For<IAuditWriter>(), NullLogger<ReeveWorkflowAuditSink>.Instance));
        Live?.Register(services);
        runs = services.BuildServiceProvider();
        Live?.AttachBus(runs);
        Registrar = NewRegistrar(owners);
        Engine = TestWorkflowEngine.Create(
            runs.GetRequiredService<IServiceScopeFactory>(), Registry, NullLoggerFactory.Instance, Reeve.Infrastructure.Tests.Automations.TestDomainMetrics.Create(),
            Substitute.For<IWorkflowExecutionNotifier>(), Options.Create(new WorkflowOptions()));
        using var db = NewDb();
        db.Users.Add(new User(userId, $"user_{userId:N}", "Test User", null, UserStatus.Active, false));
        db.SaveChanges();
    }

    public static string FixturePath { get; } = PoolFixtureAssemblies.PathOf("PluginForPool");

    public static string BlocksOnlyPath { get; } = PoolFixtureAssemblies.PathOf("PluginWithBlocksOnly");

    public PoolHostContainer Container { get; }

    public PooledPluginFactory FixtureFactory() =>
        Container.Services.GetRequiredService<PooledPluginFactories>().Create(
            FixtureTypeId, null, FixturePath,
            PluginDeclarations.Of(new PluginTypeDescriber().Describe(FixturePath, FixtureTypeId)));

    public IReadOnlyList<PooledPartsOwner> Owners { get; }

    public WorkflowBlockRegistry Registry { get; }

    public CaptureBlockFactory Capture { get; } = new();

    public FakeAssemblyPaths Paths { get; } = new();

    public PooledPartsRegistrar Registrar { get; }

    public PooledLiveParts? Live { get; }

    public WorkflowEngine Engine { get; }

    public Func<IPluginHostServices> Host { get; set; } = () => PoolHostFakes.Create(disposable: true).Host;

    public IReadOnlyList<IPluginHostServices> Facades
    {
        get
        {
            lock (facades)
            {
                return [.. facades];
            }
        }
    }

    public static Task<PooledBlockEngineRig> StartAsync(PoolTransport transport, params (string TypeId, string AssemblyPath)[] owners) =>
        StartAsync(transport, false, null, owners);

    public static Task<PooledBlockEngineRig> StartLiveAsync(PoolTransport transport, params (string TypeId, string AssemblyPath)[] owners) =>
        StartAsync(transport, true, null, owners);

    public static Task<PooledBlockEngineRig> StartLiveAsync(TimeProvider clock, params (string TypeId, string AssemblyPath)[] owners) =>
        StartAsync(PoolTransport.Pipes, true, clock, owners);

    private static async Task<PooledBlockEngineRig> StartAsync(PoolTransport transport, bool live, TimeProvider? clock, (string TypeId, string AssemblyPath)[] owners)
    {
        var chosen = owners.Length == 0 ? [(FixtureTypeId, FixturePath)] : owners;
        var container = PoolHostContainer.Build(new PoolHostContainerOptions() { Clock = clock, Transport = transport });
        var rig = new PooledBlockEngineRig(
            container, [.. chosen.Select(owner => OwnerOf(owner.TypeId, owner.AssemblyPath, "1.0.0"))], live);
        try
        {
            foreach (var owner in rig.Owners)
            {
                rig.Paths.Select(owner.PluginTypeId, new PluginAssemblyPathSelection.Resolved(owner.AssemblyPath, owner.Version, false));
            }

            await container.StartAsync();
            await container.ReplicaAsync();
            await container.NewLossRecovery(Substitute.For<IPluginInstanceManager>()).StartAsync(CancellationToken.None).WaitAsync(Guard);
            if (rig.Live is { } parts)
            {
                await parts.StartRunnerAsync(rig.runs).WaitAsync(Guard);
            }

            await rig.Registrar.RegisterBootAsync(CancellationToken.None).WaitAsync(Guard);
            return rig;
        }
        catch (Exception startFailure)
        {
            try
            {
                await rig.DisposeAsync();
            }
            catch (Exception teardownFailure)
            {
                throw new AggregateException(startFailure, teardownFailure);
            }

            throw;
        }
    }

    public PooledPartsOwner Owner(string typeId, string assemblyPath, string version, Func<PluginPartsDescriptor, PluginPartsDescriptor>? described = null)
    {
        var owner = OwnerOf(typeId, assemblyPath, version);
        if (described is not null)
        {
            owner = owner with { Declared = owner.Declared with { Parts = described(owner.Declared.Parts) } };
        }

        Paths.Select(typeId, new PluginAssemblyPathSelection.Resolved(assemblyPath, version, false));
        return owner;
    }

    public Task InstallAsync(PooledPartsOwner owner)
    {
        var swap = Registrar.Prepare(owner, owner.Version);
        swap.Blocks!.Complete([], null, RegistryCommits.Immediate);
        return Task.CompletedTask;
    }

    private static PooledPartsOwner OwnerOf(string typeId, string assemblyPath, string version) =>
        new(
            typeId, assemblyPath, version, PluginManifestPermissions.Empty,
            PluginDeclarations.Of(new PluginTypeDescriber().Describe(assemblyPath, typeId)));

    public ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    public string NewGate()
    {
        var gate = Path.Combine(Path.GetDirectoryName(NewProbe().Path)!, "gate.txt");
        gates.Add(gate);
        return gate;
    }

    public static void Open(string gate) => File.WriteAllText(gate, "open");

    public static void KillPool(PoolReplica replica)
    {
        if (replica.PoolId != PoolIds.Default)
        {
            throw new InvalidOperationException("The pool of this replica connects over the WebSocket; only the child pool is killed here.");
        }

        using var child = Process.GetProcessById(replica.ProcessId);
        child.Kill();
    }

    public async Task RunAsync(FlowBuilder flow)
    {
        var workflow = await SeedAsync(flow);
        await Engine.ExecuteAsync(workflow.Id, null, null).WaitAsync(Guard);
    }

    public async Task<Task> StartRunAsync(FlowBuilder flow)
    {
        var workflow = await SeedAsync(flow);
        return Task.Run(() => Engine.ExecuteAsync(workflow.Id, null, null));
    }

    public static FlowBuilder Flow() => new();

    public AsyncServiceScope NewRun() => runs.CreateAsyncScope();

    public static Task<WorkflowBlockSandbox?> SandboxAsync(IWorkflowBlockFactory factory, AsyncServiceScope run) =>
        new ReeveWorkflowBlockSandbox(NullLoggerFactory.Instance).SandboxAsync(factory, run.ServiceProvider, CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        try
        {
            PoolFixtureGates.ReleaseAll(gates);
            if (Live is { } parts)
            {
                await parts.DisposeAsync();
            }

            await runs.DisposeAsync();
        }
        finally
        {
            try
            {
                await Container.DisposeAsync();
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }
            }
        }
    }

    private static void IgnoreTransactions(DbContextOptionsBuilder<ReeveDbContext> options) =>
        options.ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning));

    private static void IgnoreTransactions(WarningsConfigurationBuilder warnings) =>
        warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning);

    private PooledPartsRegistrar NewRegistrar(IReadOnlyList<PooledPartsOwner> owners) =>
        new(
            Paths, TestTypeRegistry.Create(), Registry,
            Live?.TriggerRegistry ?? new TriggerPluginRegistry([], []), Live?.Reloader ?? new AutomationTriggerReloader(), new NativeBootLedger(), TestPluginRuntimeRecords.Create(),
            new SafeModeState(false, null),
            Live?.TriggerServices ?? InertTriggerServices.Create(), new FixedPoolAssignments(), (Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberSlots?)Live?.Bus ?? new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots(), new PluginTypeActivationGate(), NullLogger<PooledPartsRegistrar>.Instance, owners);

    private ReeveDbContext NewDb() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(database).ConfigureWarnings(IgnoreTransactions).Options);

    private async Task<Workflow> SeedAsync(FlowBuilder flow)
    {
        using var db = NewDb();
        var workflow = SeededWorkflow.New(
            Guid.NewGuid(), "Pooled block run", null, flow.Definition(), null, null, true, userId, DateTimeOffset.UtcNow);
        var version = new WorkflowVersion(
            Guid.NewGuid(), workflow.Id, 1, workflow.SeededDefinition(),
            workflow.SeededInputParameters(), workflow.SeededOutputParameters(),
            workflow.CreatedByUserId, workflow.CreatedAtUtc, isPublished: true, publishedAtUtc: workflow.CreatedAtUtc);
        db.WorkflowStore().Workflows.Add(workflow);
        await db.SaveBothAsync();
        workflow.SetCurrentVersion(version, workflow.CreatedAtUtc);
        db.WorkflowStore().WorkflowVersions.Add(version);
        await db.SaveBothAsync();
        return workflow;
    }
}

internal sealed record Take(string Input, string Output, string? Path = null);

internal sealed class FlowBuilder
{
    private readonly List<object> nodes = [new Dictionary<string, object?> { ["id"] = PooledBlockEngineRig.InputNodeId, ["blockTypeId"] = "WorkflowInput" }];
    private readonly List<object> edges = [];

    public FlowBuilder Block(
        string id,
        string blockTypeId,
        IReadOnlyDictionary<string, object?>? literals = null,
        object? configuration = null,
        object? errorPolicy = null,
        string? after = null)
    {
        var node = new Dictionary<string, object?> { ["id"] = id, ["blockTypeId"] = blockTypeId };
        if (configuration is not null)
        {
            node["configuration"] = configuration;
        }

        if (errorPolicy is not null)
        {
            node["errorPolicy"] = errorPolicy;
        }

        nodes.Add(node);
        var mappings = (literals ?? new Dictionary<string, object?>())
            .ToDictionary(pair => pair.Key, pair => (object)new { type = "literal", literalValue = pair.Value });
        edges.Add(Edge($"in-{id}", after ?? PooledBlockEngineRig.InputNodeId, id, mappings));
        return this;
    }

    public FlowBuilder Capture(string id, string from, params Take[] takes)
    {
        nodes.Add(new Dictionary<string, object?> { ["id"] = id, ["blockTypeId"] = CaptureBlockFactory.Id });
        var mappings = takes.ToDictionary(
            take => take.Input,
            take => take.Path is null
                ? (object)new { type = "direct", sourceOutputName = take.Output }
                : new { type = "direct", sourceOutputName = take.Output, projection = new { path = take.Path } });
        edges.Add(Edge($"out-{id}", from, id, mappings));
        return this;
    }

    public string Definition() => JsonSerializer.Serialize(new { nodes, edges });

    private static object Edge(string id, string from, string to, IReadOnlyDictionary<string, object> mappings) =>
        new { id, sourceNodeId = from, targetNodeId = to, mappings };
}

internal sealed class CaptureBlockFactory : IWorkflowBlockFactory
{
    public const string Id = "test.capture";

    private readonly Lock gate = new();
    private readonly List<(string? NodeId, IReadOnlyDictionary<string, object?> Inputs)> calls = [];

    public string BlockTypeId => Id;

    public string DisplayName => "Capture";

    public string Description => "Records the inputs of its executions.";

    public string Category => "Test";

    public IReadOnlyCollection<BlockPortDefinition> Inputs { get; } =
    [
        Port("Echoed", PortValueType.String),
        Port("Length", PortValueType.Int),
        Port("Report", PortValueType.Of("Map<String,String>")),
        Port("Values", PortValueType.Of("Map<String,String>")),
        Port("Text", PortValueType.String),
        Port("Count", PortValueType.Int),
        Port("When", PortValueType.DateTime),
        Port("Items", PortValueType.Of("Collection<Int>")),
        Port("Nothing", PortValueType.Of("String?")),
        Port("Projected", PortValueType.String),
        Port("Done", PortValueType.String),
        Port("Factory", PortValueType.Int),
        Port("Block", PortValueType.Int),
        Port("Process", PortValueType.Int),
        Port("Cached", PortValueType.Of("String?")),
        Port("Settings", PortValueType.String),
        Port("Outcome", PortValueType.String),
        Port("Code", PortValueType.String),
        Port("Type", PortValueType.String),
        Port("Message", PortValueType.String),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IReadOnlyList<(string? NodeId, IReadOnlyDictionary<string, object?> Inputs)> Calls
    {
        get
        {
            lock (gate)
            {
                return [.. calls];
            }
        }
    }

    public IReadOnlyDictionary<string, object?> Of(string nodeId) => Calls.Single(call => call.NodeId == nodeId).Inputs;

    public IWorkflowBlockPlugin Create() => new Recording(this);

    private static BlockPortDefinition Port(string name, PortValueType type) => new(name, name, type, false);

    private sealed class Recording(CaptureBlockFactory owner) : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            lock (owner.gate)
            {
                owner.calls.Add((context.NodeId, new Dictionary<string, object?>(inputs)));
            }

            return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
        }
    }
}
