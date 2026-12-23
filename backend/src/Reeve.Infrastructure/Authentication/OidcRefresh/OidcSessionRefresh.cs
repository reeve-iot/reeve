using Microsoft.Extensions.Logging;
using Reeve.Application.Authentication;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Authentication.OidcRefresh;

internal sealed partial class OidcSessionRefresh(IBackendCluster cluster, ILogger<OidcSessionRefresh> logger) : IOidcSessionRefresh
{
    public void Request(string sessionKey) => _ = SendAsync(sessionKey);

    private async Task SendAsync(string sessionKey)
    {
        try
        {
            await cluster.Grains.GetGrain<IOidcSessionRefreshGrain>(sessionKey).Refresh().ConfigureAwait(false);
        }
        catch (WorkflowHostStartingException)
        {
            LogNoSilo(logger, SessionIdFingerprint.OfKey(sessionKey));
        }
        catch (Exception exception)
        {
            LogNotSent(logger, exception, SessionIdFingerprint.OfKey(sessionKey));
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The role sync of session {SessionFingerprint} is not requested: this replica has no silo in the backend cluster.")]
    private static partial void LogNoSilo(ILogger logger, string sessionFingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The role sync of session {SessionFingerprint} could not be requested; the next request asks again.")]
    private static partial void LogNotSent(ILogger logger, Exception exception, string sessionFingerprint);
}
