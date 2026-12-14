using Reeve.Application.Automations;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed class WebhookTriggerPlugin(
    IReadOnlyDictionary<string, string> config,
    IWebhookTriggerService webhookService) : ITriggerPlugin
{
    private string? _webhookId;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        _webhookId = config.GetValueOrDefault("webhookId");
        var secret = config.GetValueOrDefault("secret");

        if (string.IsNullOrWhiteSpace(_webhookId))
        {
            throw new ArgumentException("Webhook ID is required and cannot be empty.");
        }

        webhookService.RegisterWebhook(_webhookId, context.OwnerId, secret, cancellationToken => context.FireAsync(null, null, cancellationToken));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (_webhookId != null)
        {
            webhookService.UnregisterWebhook(_webhookId);
        }
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (_webhookId != null)
        {
            webhookService.UnregisterWebhook(_webhookId);
        }
        return ValueTask.CompletedTask;
    }
}

public sealed class WebhookTriggerPluginFactory(IWebhookTriggerService webhookService) : ITriggerPluginFactory
{
    public string TriggerTypeId => "Webhook";
    public string DisplayName => "Webhook Trigger";
    public string Description => "Triggers based on an incoming HTTP request.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField("webhookId", "Webhook ID", PluginConfigFieldType.Text, true, false, null, "A unique identifier for this webhook endpoint."),
        new PluginConfigField("secret", "Secret", PluginConfigFieldType.Password, false, true, null, "An optional secret to validate incoming requests via X-Webhook-Secret header.")
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => new WebhookTriggerPlugin(config, webhookService);
}
