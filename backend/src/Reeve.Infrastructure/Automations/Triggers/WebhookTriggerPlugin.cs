using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed class WebhookTriggerPlugin : ITriggerPlugin
{
    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class WebhookTriggerPluginFactory : ITriggerPluginFactory
{
    public string TriggerTypeId => "Webhook";
    public string DisplayName => "Webhook Trigger";
    public string Description => "Triggers based on an incoming HTTP request.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField("webhookId", "Webhook ID", PluginConfigFieldType.Text, true, false, null, "A unique identifier for this webhook endpoint."),
        new PluginConfigField("secret", "Secret", PluginConfigFieldType.Password, false, true, null, "An optional secret to validate incoming requests via X-Webhook-Secret header.")
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => new WebhookTriggerPlugin();
}
