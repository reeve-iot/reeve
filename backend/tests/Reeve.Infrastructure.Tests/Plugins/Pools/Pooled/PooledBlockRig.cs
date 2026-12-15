using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class PooledBlockRig : IAsyncDisposable
{
    public const string EchoId = "scope-fixture.echo";

    public static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ServiceProvider provider;
    private readonly List<IPluginHostServices> facades = [];
    private int hostBuilds;

    private PooledBlockRig(ScopeRig scopes, PooledBlockForwarding? forwarding = null)
    {
        Scopes = scopes;
        Owner = new PooledPartsOwner(ScopeRig.TypeId, scopes.NewAssembly([1, 2, 3]), "1.0.0", PluginManifestPermissions.Empty, PooledPartsRig.NoParts);
        var hostFactory = Substitute.For<IPluginHostServicesFactory>();
        hostFactory.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Interlocked.Increment(ref hostBuilds);
                var facade = PoolHostFakes.Create(disposable: true).Host;
                facade.GrantedPermissions.Returns(GrantedPermissions);
                lock (facades)
                {
                    facades.Add(facade);
                }

                HostBuilt?.Invoke(call.Arg<PluginHostServicesContext>().PluginTypeId);
                return Task.FromResult(facade);
            });
        var systemUsers = Substitute.For<IPluginSystemUserResolver>();
        systemUsers.GetSystemUserIdAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Guid.NewGuid()));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        services.AddSingleton(hostFactory);
        services.AddSingleton(systemUsers);
        services.AddSingleton(new PooledBlockRuntime(scopes.Scopes, scopes.Bindings, scopes.Handles, forwarding ?? BlockForwardingDoubles.Never(), Clock));
        services.AddSingleton<ReeveWorkflowBlockSandbox>();
        services.AddWorkflowBlockFacadeScope();
        provider = services.BuildServiceProvider();
    }

    public ScopeRig Scopes { get; }

    public IReadOnlyCollection<string> GrantedPermissions { get; set; } = ["devices.read"];

    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero));

    public PooledPartsOwner Owner { get; }

    public Action<string>? HostBuilt { get; set; }

    public int HostBuilds => hostBuilds;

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

    public static async Task<PooledBlockRig> StartAsync(PooledBlockForwarding? forwarding = null) =>
        new(await ScopeRig.StartAsync(), forwarding);

    public IServiceScopeFactory ScopeFactory => provider.GetRequiredService<IServiceScopeFactory>();

    public static BlockTypeDescriptor Block(
        string blockTypeId = EchoId,
        IReadOnlyList<BlockPortDescriptor>? inputs = null,
        IReadOnlyList<BlockPortDescriptor>? outputs = null) =>
        new(
            blockTypeId, blockTypeId, "A block of the scope fixture.", "Fixture",
            inputs ?? [Port("Text", "String"), Port("When", "DateTime"), Port("Items", "Collection<Int>")],
            outputs ?? [Port("Result", "String"), Port("Count", "Int"), Port("Stamp", "DateTime")],
            [], false, false, null, false, false, false, [], [], false, false, false, null);

    public static BlockPortDescriptor Port(string name, string type, bool sensitive = false) =>
        new(name, name, type, false, null, [], sensitive);

    public PooledWorkflowBlockFactory Factory(BlockTypeDescriptor? descriptor = null, PooledPartsOwner? owner = null) =>
        new(owner ?? Owner, descriptor ?? Block());

    public AsyncServiceScope NewRun() => provider.CreateAsyncScope();

    public Task<WorkflowBlockSandbox?> SandboxAsync(IWorkflowBlockFactory factory, AsyncServiceScope run, CancellationToken cancellationToken = default) =>
        provider.GetRequiredService<ReeveWorkflowBlockSandbox>().SandboxAsync(factory, run.ServiceProvider, cancellationToken);

    public async Task<WorkflowBlockContext> ContextAsync(
        PooledWorkflowBlockFactory factory,
        AsyncServiceScope run,
        IReadOnlyDictionary<string, ClosedPortType>? types = null,
        IWorkflowBlockSecrets? secrets = null)
    {
        var sandbox = (await SandboxAsync(factory, run))!;
        return Context(sandbox, factory, types, secrets);
    }

    public static WorkflowBlockContext Context(
        WorkflowBlockSandbox sandbox,
        PooledWorkflowBlockFactory factory,
        IReadOnlyDictionary<string, ClosedPortType>? types = null,
        IWorkflowBlockSecrets? secrets = null)
    {
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            NodeId = "n",
            Logger = NullLogger.Instance,
            Services = sandbox.BlockServices,
            HostServices = sandbox.HostServices,
            Types = types ?? new Dictionary<string, ClosedPortType>(),
            DeclaredOutputs = ["Result"],
        };
        return secrets is null
            ? context
            : new WorkflowBlockContext
            {
                ExecutionId = context.ExecutionId,
                UserId = context.UserId,
                NodeId = context.NodeId,
                Logger = context.Logger,
                Services = context.Services,
                HostServices = context.HostServices,
                Types = context.Types,
                DeclaredOutputs = context.DeclaredOutputs,
                Secrets = secrets,
            };
    }

    public static async Task<IReadOnlyDictionary<string, ClosedPortType>> TypesOf(
        PooledWorkflowBlockFactory factory,
        IReadOnlyDictionary<string, object?>? literals = null,
        IWorkflowTypeRegistry? registry = null,
        IReadOnlyDictionary<string, string>? configuration = null)
    {
        var mappings = new Dictionary<string, object?>();
        foreach (var (input, value) in literals ?? new Dictionary<string, object?>())
        {
            mappings[input] = new { type = "literal", literalValue = value };
        }

        var definition = new WorkflowDefinition
        {
            Nodes =
            [
                new WorkflowNodeDefinition { Id = "start", BlockTypeId = WorkflowGraphHelpers.WorkflowInputBlockTypeId },
                new WorkflowNodeDefinition
                {
                    Id = "n",
                    BlockTypeId = factory.BlockTypeId,
                    Config = (configuration ?? new Dictionary<string, string>())
                        .ToDictionary(entry => entry.Key, entry => JsonSerializer.SerializeToElement(entry.Value), StringComparer.Ordinal),
                },
            ],
            Edges =
            [
                new WorkflowConnectionDefinition { Id = "e", SourceNodeId = "start", TargetNodeId = "n", Mappings = JsonSerializer.SerializeToElement(mappings) },
            ],
        };
        var typeRegistry = registry ?? TestTypeRegistry.Create();
        var result = await WorkflowCompiler.CompileAsync(
            definition,
            new OneBlock(BlockShape.FromPlugin(factory, typeRegistry)),
            CanvasSignature.Empty,
            new CompilationOptions { TypeRegistry = typeRegistry }).WaitAsync(HangGuard);
        Assert.True(result.Diagnostics.Count == 0 && result.Fault is null, "The fixture workflow must compile.");
        return result.Program!.Canvases.Single().Nodes.Single(node => node.NodeId == "n").Types;
    }

    public async Task ReplacePoolAsync(int poolNumber)
    {
        var lost = Scopes.Replica.ReplicaId;
        await Scopes.LosePoolAsync();
        await Scopes.PassGraceAsync();
        Scopes.Bindings.UnbindReplica(lost);
        await Scopes.ConnectNewPoolAsync(poolNumber);
    }

    public async ValueTask DisposeAsync()
    {
        await provider.DisposeAsync();
        await Scopes.DisposeAsync();
    }

    private sealed class OneBlock(BlockShape shape) : IBlockShapeSource
    {
        public BlockShape? Find(string blockTypeId) =>
            string.Equals(blockTypeId, shape.BlockTypeId, StringComparison.OrdinalIgnoreCase) ? shape : null;
    }
}
