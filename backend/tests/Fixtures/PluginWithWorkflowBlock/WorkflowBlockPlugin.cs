using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.WorkflowBlockFixture;

/// <summary>An IPluginFactory whose PluginTypeId is a literal, so pre-flight can recover it from IL.</summary>
public sealed class WorkflowBlockPluginFactory : IPluginFactory
{
    public string PluginTypeId => "workflow-block-fixture";
    public string DisplayName => "Workflow Block Fixture";
    public string Description => "Fixture whose types implement interfaces from host-shared assemblies.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => throw new NotSupportedException();
}

/// <summary>Implements an interface from ReeveWorkflow.Abstractions, which the host shares with plugins.</summary>
public sealed class FixtureBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "fixture.block";
    public string DisplayName => "Fixture block";
    public string Description => "Fixture block.";
    public string Category => "Fixture";
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
}

/// <summary>Implements an interface from Microsoft.Extensions.Logging.Abstractions, another host-shared assembly.</summary>
public sealed class FixtureLoggerProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => throw new NotSupportedException();
    public void Dispose() { }
}
