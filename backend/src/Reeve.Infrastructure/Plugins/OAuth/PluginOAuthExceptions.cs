namespace Reeve.Infrastructure.Plugins.OAuth;

public sealed class PluginOAuthDefinitionRejectedException(string pluginTypeId, string reason)
    : InvalidOperationException($"OAuth definition rejected for plugin '{pluginTypeId}': {reason}.")
{
    public const string TokenEndpointNotGranted = "oauth_token_endpoint_not_granted";

    public string Reason { get; } = reason;
}
