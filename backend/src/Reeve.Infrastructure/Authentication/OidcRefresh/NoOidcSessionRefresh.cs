using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication.OidcRefresh;

public sealed class NoOidcSessionRefresh : IOidcSessionRefresh
{
    public void Request(string sessionKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionKey);
    }
}
