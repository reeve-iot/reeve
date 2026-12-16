using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Tests.Shared;

internal sealed class ScriptPluginBlockFactory(
    Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>>? run = null) : IPluginScopedBlockFactory
{
    private readonly Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>>? _run = run;

    private int _runs;

    public int Runs => Volatile.Read(ref _runs);

    public string BlockTypeId => WorkflowScriptingSwitch.ScriptBlockTypeId;

    public string OwnerPluginTypeId => WorkflowScriptingSwitch.ScriptPluginTypeId;

    public PluginManifestPermissions RequestedFallback => PluginManifestPermissions.Empty;

    public string DisplayName => "C# Script";

    public string Description => "A stand-in for the block of the plugin csharp-script.";

    public string Category => "Scripting";

    public bool IsIdempotent => false;

    public bool HasDynamicPorts => false;

    public bool IsPrivileged => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition("Code", "C# Code", ConfigFieldType.Code, Required: true),
        new BlockConfigFieldDefinition("InputPorts", "Input Ports", ConfigFieldType.String, Required: false),
        new BlockConfigFieldDefinition("OutputPorts", "Output Ports", ConfigFieldType.String, Required: false),
    ];

    public IWorkflowBlockPlugin Create() => new Block(this);

    public static WorkflowBlockRegistry RegistryWith(params IWorkflowBlockFactory[] others) =>
        new([.. others, new ScriptPluginBlockFactory()], [], true);

    public static Registration RegisterIn(WorkflowBlockRegistry registry)
    {
        var factory = new ScriptPluginBlockFactory();
        registry.ReplaceOwnedBlocks(WorkflowScriptingSwitch.ScriptPluginTypeId, [factory]);
        return new Registration(registry, factory);
    }

    internal sealed class Registration(WorkflowBlockRegistry registry, ScriptPluginBlockFactory factory) : IDisposable
    {
        public int Runs => factory.Runs;

        public void Dispose() => registry.ReplaceOwnedBlocks(WorkflowScriptingSwitch.ScriptPluginTypeId, []);
    }

    private sealed class Block(ScriptPluginBlockFactory factory) : IWorkflowBlockPlugin
    {
        public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
            IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref factory._runs);
            return Task.FromResult(factory._run?.Invoke(inputs) ?? new Dictionary<string, object?>());
        }
    }
}
