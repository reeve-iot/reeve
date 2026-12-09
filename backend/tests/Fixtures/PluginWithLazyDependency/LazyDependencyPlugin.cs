using System.Runtime.CompilerServices;
using Cronos;
using Microsoft.AspNetCore.Routing;
using Newtonsoft.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using ReeveWorkflow.Abstractions;

namespace PluginWithLazyDependency;

/// <summary>Every product the loader keeps reaches its private dependency only on first call, so the
/// dependency is resolved through the plugin's load context long after the loader has returned.</summary>
public static class PrivateDependency
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Touch() => JsonConvert.SerializeObject(new { loaded = true });
}

public static class HealthDependency
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Touch() => CronExpression.Parse("* * * * *").ToString();
}

public sealed class LazyDependencyRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new LazyDependencyFactory()];
}

public sealed class LazyDependencyFactory : IPluginFactory
{
    public string PluginTypeId => "lazy-dependency";
    public string DisplayName => "Lazy Dependency";
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        PrivateDependency.Touch();
        return new LazyDependencyPluginInstance();
    }
}

public sealed class LazyDependencyPluginInstance : IReevePlugin
{
    private int healthReads;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public PluginHealthReport GetHealth()
    {
        var read = Interlocked.Increment(ref healthReads);
        if (read > 1)
        {
            HealthDependency.Touch();
        }

#if LAZY_DEPENDENCY_UPDATED
        return new PluginHealthReport(PluginHealthStatus.Healthy, $"updated read {read}", DateTimeOffset.UtcNow);
#else
        return new PluginHealthReport(PluginHealthStatus.Healthy, $"read {read}", DateTimeOffset.UtcNow);
#endif
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

// The load gate reads every block's declaration, so the first call that reaches the dependency is the block's Create.
public sealed class LazyDependencyBlocks : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => [new LazyDependencyBlockFactory()];
}

public sealed class LazyDependencyBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "lazy-dependency-block";
    public string DisplayName => "Lazy Dependency Block";
    public string Description => "Fixture";
    public string Category => "Fixture";
    // One typed port, so the gate's port grading runs in the probe too.
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [new("Count", "Count", PortValueType.Int, false)];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create()
    {
        PrivateDependency.Touch();
        return new LazyDependencyBlock();
    }
}

public sealed class LazyDependencyBlock : IWorkflowBlockPlugin
{
    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>());
}

public sealed class LazyDependencyTriggers : ITriggerPluginRegistration
{
    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories()
    {
        PrivateDependency.Touch();
        return [];
    }
}

public sealed class LazyDependencyAlertSubscriber : ISystemAlertSubscriber
{
    public LazyDependencyAlertSubscriber() => PrivateDependency.Touch();

    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}
