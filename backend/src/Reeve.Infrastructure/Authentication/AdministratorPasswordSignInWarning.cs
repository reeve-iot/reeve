using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Authentication;

internal sealed partial class AdministratorPasswordSignInWarning(ILogger<AdministratorPasswordSignInWarning> logger) : IPostConfigureOptions<OidcOptions>
{
    private int logged;

    public void PostConfigure(string? name, OidcOptions options)
    {
        if (options.AdministratorPasswordSignIn && Interlocked.Exchange(ref logged, 1) == 0)
        {
            LogAdministratorPasswordSignInIsOn(logger);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Authentication:Oidc:AdministratorPasswordSignIn is on: an administrator can sign in with a password even while local login is disabled. Remove the setting once the identity provider works again.")]
    private static partial void LogAdministratorPasswordSignInIsOn(ILogger logger);
}
