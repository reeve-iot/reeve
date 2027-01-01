using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins.OAuth;

public sealed class OAuthReauthAlert(
    IPluginIssueRegistryFactory registries,
    ILogger<OAuthReauthAlert> logger)
{
    public const string Code = "oauth.reauth_required";

    public async Task RaiseAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        try
        {
            await registries.Create(pluginInstanceId).RaiseIssueAsync(new IssueReport
            {
                Code = Code,
                Severity = IssueSeverity.Error,
                Message = "The provider no longer accepts this integration's sign-in, so it cannot reach the provider until someone signs in again.",
                FixHint = "On the Plugins page, choose **Edit configuration** on this instance and sign in to the provider again. " +
                    "If the plugin offers no Edit configuration, remove the instance and add it again.",
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The re-authorisation alert of plugin instance {InstanceId} was not raised; the next attempt to refresh tries again.", pluginInstanceId);
        }
    }

    public async Task ClearAsync(Guid pluginInstanceId, CancellationToken cancellationToken)
    {
        try
        {
            await registries.Create(pluginInstanceId).ClearIssueAsync(Code, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The re-authorisation alert of plugin instance {InstanceId} was not cleared.", pluginInstanceId);
        }
    }
}
