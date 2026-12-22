using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Infrastructure.Security;
using StackExchange.Redis;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterCredentialProtection(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton<IHubCredentialRevocationNotifier, Reeve.Infrastructure.Authentication.ClusterHubCredentialRevocationNotifier>();
        services.AddDataProtection()
            .PersistKeysToDbContext<ReeveDbContext>();
        services.AddDataProtectionKekEncryptor();
        services.AddMemoryCache();

        services.AddSingleton<DeviceViewerSnapshotProvider>();
        services.AddSingleton<IDeviceViewerSnapshotProvider>(sp => sp.GetRequiredService<DeviceViewerSnapshotProvider>());
        services.AddSingleton<DeviceAccessChangeSource>();
        services.AddSingleton<IDeviceAccessChangeSource>(sp => sp.GetRequiredService<DeviceAccessChangeSource>());
        services.AddSingleton<IAdminPermissionRecheckNotifier, AdminPermissionRecheckNotifier>();
        services.AddScoped<DeviceAccessContextProvider>();
    }

    private static void RegisterSessions(IServiceCollection services)
    {
        services.AddScoped<RedisSessionStore>();
        services.AddScoped<ISessionStore>(sp => new Reeve.Infrastructure.Authentication.AlertSignInSessionStore(
            sp.GetRequiredService<RedisSessionStore>(),
            sp.GetRequiredService<Reeve.Application.Alerts.IAlertSignInStateStore>(),
            sp.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Reeve.Infrastructure.Authentication.AlertSignInSessionStore>>()));
        services.AddSingleton<SessionSlideThrottle>();
        services.AddScoped<IUserGrantSource, SnapshotUserGrantSource>();
        services.AddSingleton<OidcRoleSyncGate>();
        services.AddScoped<Reeve.Application.Configuration.IOidcSettingsReader, OidcSettingsReader>();
        services.AddSingleton(sp => new OidcSettingsResolver(
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<IntegrationSettingsStore>>(),
            sp.GetRequiredService<Reeve.Application.Abstractions.IKnownSecretRegistry>()));
    }

    private static void RegisterRateLimits(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<RateLimitingStorageOptions>()
            .Bind(configuration.GetSection(RateLimitingStorageOptions.SectionName))
            .ValidateAnnotations<RateLimitingStorageOptions, RateLimitingStorageOptionsAnnotationsValidator>(RateLimitingStorageOptions.SectionName)
            .ValidateOnStart();
        services.AddDistributedRateLimitStorage();
    }

    private static void RegisterSignInOptions(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName))
            .ValidateAnnotations<JwtOptions, JwtOptionsAnnotationsValidator>(JwtOptions.SectionName)
            .ValidateOnStart();

        services.AddOidcOptions(configuration);

        services
            .AddOptions<BootstrapAdminOptions>()
            .Bind(configuration.GetSection(BootstrapAdminOptions.SectionName))
            .ValidateAnnotations<BootstrapAdminOptions, BootstrapAdminOptionsAnnotationsValidator>(BootstrapAdminOptions.SectionName)
            .ValidateOnStart();
    }

    private static void RegisterLoginLockout(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<LoginLockoutOptions>()
            .Bind(configuration.GetSection(LoginLockoutOptions.SectionName))
            .ValidateAnnotations<LoginLockoutOptions, LoginLockoutOptionsAnnotationsValidator>(LoginLockoutOptions.SectionName)
            .ValidateOnStart();
    }

    private static void RegisterAuthentication(IServiceCollection services, IConfiguration configuration)
    {
        var jwtOptions = configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SigningKey));

        services
            .AddAuthentication(options =>
            {
                options.DefaultScheme = SessionCookieDefaults.SchemeName;
                options.DefaultAuthenticateScheme = SessionCookieDefaults.SchemeName;
                options.DefaultChallengeScheme = SessionCookieDefaults.SchemeName;
            })
            .AddScheme<SessionCookieAuthenticationOptions, SessionCookieAuthenticationHandler>(
                SessionCookieDefaults.SchemeName, options => options.TimeProvider = TimeProvider.System)
            .AddScheme<PatAuthenticationOptions, PatAuthenticationHandler>(PatAuthenticationDefaults.SchemeName, _ => { })
            .AddScheme<WorkloadRestAuthenticationOptions, WorkloadRestAuthenticationHandler>(WorkloadRestAuthenticationDefaults.SchemeName, _ => { })
            .AddPolicyScheme(PatAuthenticationDefaults.CookieOrPatSchemeName, PatAuthenticationDefaults.CookieOrPatSchemeName, options =>
            {
                options.ForwardDefaultSelector = SelectCookieOrPatScheme;
            })
            .AddPolicyScheme(
                WorkloadRestAuthenticationDefaults.CookieOrPatOrWorkloadRestSchemeName,
                WorkloadRestAuthenticationDefaults.CookieOrPatOrWorkloadRestSchemeName,
                options =>
                {
                    options.ForwardDefaultSelector = context =>
                        WorkloadRestAuthenticationDefaults.SelectScheme(context.Request.Headers.Authorization.ToString());
                })
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtOptions.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwtOptions.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = signingKey,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                    NameClaimType = ClaimTypes.Name,
                    RoleClaimType = AuthenticationConstants.RolesClaim
                };
            });
    }

    private static void RegisterAuthorization(IServiceCollection services)
    {
        services.AddAuthorization(ReeveAuthorizationPolicies.Add);
    }

    private static void RegisterOidcClient(IServiceCollection services)
    {
        services.AddSingleton(sp => new OidcSigningKeyRefetchGate(sp.GetRequiredService<TimeProvider>()));
        services.AddOidcBackchannelClient();
    }

    private static void RegisterPasswords(IServiceCollection services)
    {
        services.AddScoped<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.AddSingleton<Reeve.Application.Abstractions.IPasswordPolicyValidator, Reeve.Infrastructure.Authentication.PasswordPolicyValidator>();
        services.AddSingleton<ISystemClock, SystemClock>();
        services.AddSingleton<ITokenService, JwtTokenService>();
    }

    private static void RegisterLogin(IServiceCollection services)
    {
        services.AddSingleton<LoginAttemptGate>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IPersonalAccessTokenService, PersonalAccessTokenService>();
    }

    private static void RegisterSecondFactors(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<Reeve.Application.Authorization.IPatScopeValidator, Reeve.Application.Authorization.PatScopeValidator>();
        services.AddScoped<Reeve.Application.Authorization.IPatScopeDeviceLookup, Reeve.Infrastructure.Authorization.PatScopeDeviceLookup>();
        services.AddScoped<Reeve.Application.Authorization.IPatScopeFilter, Reeve.Infrastructure.Authorization.PatScopeFilter>();
        services.AddScoped<ITotpService, TotpService>();
        services.AddScoped<IBackupCodeService, BackupCodeService>();
        services.AddSingleton<ITotpResetTokenService, RedisTotpResetTokenService>();
        services.AddSingleton<TotpSecretEncryptor>();

        services.AddSingleton<ITotpChallengeStore, RedisTotpChallengeStore>();
        services.AddSingleton<IStepUpTokenStore, RedisStepUpTokenStore>();

        services.AddScoped<IStepUpService, StepUpService>();

        services.AddScoped<ISignInMethodReader, SignInMethodReader>();

        services.AddScoped<IPasswordVerifier, PasswordVerifier>();

        services.AddSingleton<IValidateOptions<WebAuthnOptions>, WebAuthnOptionsValidator>();
        services
            .AddOptions<WebAuthnOptions>()
            .Bind(configuration.GetSection(WebAuthnOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IWebAuthnChallengeStore, RedisWebAuthnChallengeStore>();
        services.AddSingleton<IOidcHandoffStore, RedisOidcHandoffStore>();

        services.AddScoped<IWebAuthnService, WebAuthnService>();
        services.AddScoped<IAuthorizationService, AuthorizationService>();
    }

    private static string SelectCookieOrPatScheme(Microsoft.AspNetCore.Http.HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return SessionCookieDefaults.SchemeName;
        }

        var trimmed = header.AsSpan().TrimStart();
        const string bearer = "Bearer ";
        if (trimmed.Length <= bearer.Length)
        {
            return SessionCookieDefaults.SchemeName;
        }

        if (!trimmed[..bearer.Length].Equals(bearer.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return SessionCookieDefaults.SchemeName;
        }

        var value = trimmed[bearer.Length..].TrimStart();
        return value.StartsWith(PatAuthenticationDefaults.TokenPrefix.AsSpan(), StringComparison.Ordinal)
            ? PatAuthenticationDefaults.SchemeName
            : SessionCookieDefaults.SchemeName;
    }

    internal static IServiceCollection AddOidcOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<OidcOptions>()
            .Bind(configuration.GetSection(OidcOptions.SectionName))
            .ValidateAnnotations<OidcOptions, OidcOptionsAnnotationsValidator>(OidcOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<OidcOptions>, AdministratorPasswordSignInWarning>());
        return services;
    }

    internal static IHttpClientBuilder AddOidcBackchannelClient(this IServiceCollection services)
    {
        services.TryAddTransient<Reeve.Egress.SafeRedirectHandler>();
        return services.AddHttpClient<IOidcBackchannelClient, OidcBackchannelClient>()
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                var privateMetadata = sp.GetRequiredService<IConfiguration>().GetValue<bool>(OidcBackchannelClient.AllowPrivateMetadataKey);
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, allowAutoRedirect: false,
                    tlsSubsystem: "core:oidc", privateNetworkOpen: privateMetadata);
            })
            .AddEgressAttribution("core:oidc")
            .AddHttpMessageHandler<Reeve.Egress.SafeRedirectHandler>()
            .ConfigureHttpClient((sp, client) =>
                client.Timeout = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value.RequestTimeout);
    }
}
