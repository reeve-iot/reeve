using PluginWithPartialTypeLoad.Missing;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace PluginWithPartialTypeLoad;

public sealed class PartialTypeLoadRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new PartialTypeLoadFactory()];
}

public sealed class PartialTypeLoadFactory : IPluginFactory
{
    public string PluginTypeId => "partial-type-load";
    public string DisplayName => "Partial Type Load";
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new PartialTypeLoadPlugin();
}

public sealed class PartialTypeLoadPlugin : IReevePlugin
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public PluginHealthReport GetHealth() => throw new NotSupportedException("Fixture only.");
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Loads: nothing in its signature needs the missing assembly.</summary>
public sealed class PartialTypeLoadAlertSubscriber : ISystemAlertSubscriber
{
    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Cannot load once the missing assembly is absent, which makes the assembly's type list partial.</summary>
public sealed class BrokenAlertSubscriber : MissingBase, ISystemAlertSubscriber
{
    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}
