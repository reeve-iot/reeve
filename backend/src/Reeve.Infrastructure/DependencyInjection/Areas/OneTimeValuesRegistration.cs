using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.OneTime;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterOneTimeValues(IServiceCollection services)
    {
        services.AddScoped<IOneTimeTokens, PostgresOneTimeTokens>();
        services.AddScoped<ITotpResetTokenService, TotpResetTokenService>();
        services.AddScoped<ITotpChallengeStore, TotpChallengeStore>();
        services.AddScoped<IStepUpTokenStore, StepUpTokenStore>();
        services.AddScoped<IWebAuthnChallengeStore, WebAuthnChallengeStore>();
        services.AddScoped<IOidcHandoffStore, OidcHandoffStore>();
    }
}
