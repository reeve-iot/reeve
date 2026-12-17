using Reeve.Contracts;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Application.Plugins;

public static class ConfigFlowStepMapping
{
    public static ConfigFlowStepDto ToResponse(this ConfigFlowStep step) => new()
    {
        Id = step.Id,
        Title = step.Title,
        Description = step.Description,
        Mode = step.Mode.ToString(),
        Fields = step.Fields?.Select(f => f.ToResponse()).ToArray(),
        OAuthAuthorizationUrl = step.OAuthAuthorizationUrl,
        PollIntervalMs = step.PollIntervalMs,
        AllowBack = step.AllowBack,
        ClientValueKind = step.ClientValueKind,
        ClientValueHints = step.ClientValueHints,
    };
}
