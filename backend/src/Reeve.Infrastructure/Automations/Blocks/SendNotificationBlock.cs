using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class SendNotificationBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        if (!inputs.TryGetValue("Title", out var titleObj) || titleObj is not string)
        {
            throw new ArgumentException("Title is required.");
        }
        var title = (string)titleObj;

        if (!inputs.TryGetValue("Message", out var messageObj) || messageObj is not string)
        {
            throw new ArgumentException("Message is required.");
        }
        var message = (string)messageObj;

        var level = inputs.TryGetValue("Level", out var levelObj) && levelObj is string levelStr
            && levelStr.Trim().Length > 0
            ? levelStr
            : "info";

        var notificationService = context.Services.GetRequiredService<IAutomationNotificationService>();
        await notificationService.SendNotificationAsync(
            context.UserId, title, message, level, cameraMedia: null, cancellationToken);

        return new Dictionary<string, object?>();
    }
}

public sealed class SendNotificationBlockFactory : IWorkflowBlockFactory
{
    private const string MessageField = "Message";
    private const string TitleField = "Title";

    public string BlockTypeId => "SendNotification";
    public string DisplayName => "Send Notification";
    public string Description =>
        "Stores a notification for the automation's owner and hands it to every notification channel. The step succeeds " +
        "once the notification is accepted for delivery; a channel that fails is named in the log and retried for 24 hours.";
    public string Category => "Communication";
    public bool IsIdempotent => false;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => new[]
    {
        new BlockPortDefinition(TitleField, TitleField, PortValueType.String, true),
        new BlockPortDefinition(MessageField, MessageField, PortValueType.String, true),
        new BlockPortDefinition("Level", "Level (info, warning, error)", PortValueType.String, false)
    };

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema => new[]
    {
        new BlockConfigFieldDefinition(TitleField, TitleField, ConfigFieldType.String, Required: false,
            Description: "The notification title. Type it here, or wire it from an upstream block's output."),
        new BlockConfigFieldDefinition(MessageField, MessageField, ConfigFieldType.String, Required: false,
            Description: "The notification body."),
        new BlockConfigFieldDefinition("Level", "Level", ConfigFieldType.String, Required: false, DefaultValue: "info",
            Description: "Severity: info, warning or error. Defaults to info when left blank.")
    };

    public IWorkflowBlockPlugin Create() => new SendNotificationBlock();
}
