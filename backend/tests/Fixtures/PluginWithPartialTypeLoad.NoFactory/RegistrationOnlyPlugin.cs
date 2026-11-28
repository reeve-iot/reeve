using PluginWithPartialTypeLoad.Missing;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace PluginWithPartialTypeLoad.NoFactory;

public sealed class RegistrationOnlyRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [];
}

/// <summary>Loads: nothing in its signature needs the missing assembly.</summary>
public sealed class RegistrationOnlyAlertSubscriber : ISystemAlertSubscriber
{
    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Cannot load once the missing assembly is absent, which makes the assembly's type list partial.</summary>
public sealed class RegistrationOnlyBrokenTriggers : MissingBase, ITriggerPluginRegistration
{
    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() => [];
}
