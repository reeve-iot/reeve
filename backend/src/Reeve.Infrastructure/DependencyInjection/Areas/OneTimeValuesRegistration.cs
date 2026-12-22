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
        services.AddSingleton<ITotpResetTokenService, RedisTotpResetTokenService>();
        services.AddSingleton<ITotpChallengeStore, RedisTotpChallengeStore>();
        services.AddSingleton<IStepUpTokenStore, RedisStepUpTokenStore>();
        services.AddSingleton<IWebAuthnChallengeStore, RedisWebAuthnChallengeStore>();
        services.AddSingleton<IOidcHandoffStore, RedisOidcHandoffStore>();
    }
}
