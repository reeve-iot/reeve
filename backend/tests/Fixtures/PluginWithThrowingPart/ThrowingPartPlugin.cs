using Microsoft.AspNetCore.Routing;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace PluginWithThrowingPart;

public sealed class ThrowingPartRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new ThrowingPartFactory()];
}

public sealed class ThrowingPartFactory : IPluginFactory
{
    public string PluginTypeId => "throwing-part";
    public string DisplayName => "Throwing Part";
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}

public sealed class ThrowingPartAlertSubscriber : ISystemAlertSubscriber
{
    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}

public sealed class ThrowingPartTriggers : ITriggerPluginRegistration
{
    public ThrowingPartTriggers() => throw new InvalidOperationException("Fixture: the trigger registration cannot be built.");

    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() => [];
}
