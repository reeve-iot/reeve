using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterSessions(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<SessionOptions>, SessionOptionsValidator>();
        services
            .AddOptions<SessionOptions>()
            .Bind(configuration.GetSection(SessionOptions.SectionName))
            .ValidateAnnotations<SessionOptions, SessionOptionsAnnotationsValidator>(SessionOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<SessionTokenProtector>();

        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<PostgresSessionStore>(sp, TimeProvider.System));
        services.AddScoped<ISessionStore>(sp => new Reeve.Infrastructure.Authentication.AlertSignInSessionStore(
            sp.GetRequiredService<PostgresSessionStore>(),
            sp.GetRequiredService<Reeve.Application.Alerts.IAlertSignInStateStore>(),
            sp.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Reeve.Infrastructure.Authentication.AlertSignInSessionStore>>()));
        services.AddScoped<IUserGrantSource, DatabaseUserGrantSource>();
    }
}
