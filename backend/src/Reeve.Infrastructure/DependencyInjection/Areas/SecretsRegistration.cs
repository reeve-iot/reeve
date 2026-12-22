using System.Net.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Secrets;
using Reeve.Egress;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterKnownSecrets(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<KnownSecretRegistryOptions>()
            .Bind(configuration.GetSection("Observability:KnownSecrets"))
            .Validate(options => options.MinimumLength > 0 && options.MaximumValues > 0
                && options.MaximumMemoryBytes > 0 && options.MaximumObservedValueBytes > 0
                && options.RotationRetention >= TimeSpan.Zero);
        services.TryAddSingleton<KnownSecretRegistry>(sp => new KnownSecretRegistry(
            sp.GetRequiredService<IOptions<KnownSecretRegistryOptions>>().Value));
        services.TryAddSingleton<IKnownSecretRegistry>(sp => sp.GetRequiredService<KnownSecretRegistry>());
    }

    public static IReadOnlyDictionary<string, string> ResolveStartupSecretReferencesAsync(
        IConfiguration configuration, IReadOnlyDictionary<string, string> references,
        CancellationToken cancellationToken = default)
        => ResolveStartupSecretReferencesAsync(configuration, references, configureServices: null, cancellationToken);

    internal static IReadOnlyDictionary<string, string> ResolveStartupSecretReferencesAsync(
        IConfiguration configuration, IReadOnlyDictionary<string, string> references,
        Action<IServiceCollection>? configureServices, CancellationToken cancellationToken = default)
    {
        if (references.Count == 0) return new Dictionary<string, string>();
        using var provider = CreateStartupSecretReferenceServiceProvider(configuration, configureServices);
        var resolver = provider.GetRequiredService<ISecretResolver>();
        var logger = provider.GetRequiredService<ILogger<StartupSecretReferenceResolver>>();
        var timeoutSeconds = int.TryParse(Environment.GetEnvironmentVariable("REEVE_SECRET_REF_TIMEOUT_SECONDS"), out var parsed)
            ? Math.Clamp(parsed, 1, 3600) : 240;
        return new StartupSecretReferenceResolver(resolver, logger, TimeProvider.System).ResolveAsync(
            references, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken).GetAwaiter().GetResult();
    }

    internal static ServiceProvider CreateStartupSecretReferenceServiceProvider(
        IConfiguration configuration, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddSimpleConsole());
        services.AddHttpClient();
        RegisterSecretProviders(services, configuration);
        var knownSecrets = new KnownSecretRegistry(
            configuration.GetSection("Observability:KnownSecrets").Get<KnownSecretRegistryOptions>() ?? new KnownSecretRegistryOptions());
        services.AddSingleton<IKnownSecretRegistry>(knownSecrets);
        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static void RegisterSecretProviders(IServiceCollection services, IConfiguration configuration)
    {
        services.AddHostTlsTrust(configuration);
        services.AddSingleton<SecretDiagnosticsSnapshot>();
        var section = configuration.GetSection("SecretProviders");
        var configured = section.GetChildren().ToArray();
        var providerOptions = new Dictionary<string, VaultProviderOptions>(StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in configured)
        {
            var parameters = provider.GetSection("Parameters");
            SecretProviderConfigurationValidator.RejectReferences(provider.Key, parameters);
            var id = provider["Id"] ?? string.Empty;
            var type = provider["Type"] ?? string.Empty;
            SecretProviderConfigurationValidator.ValidateId(provider.Key, id, seenIds);
            if (!type.Equals("vault", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"SecretProviders entry '{provider.Key}' has unknown type '{type}'.");
            var options = parameters.Get<VaultProviderOptions>() ?? new VaultProviderOptions();
            options = new VaultProviderOptions
            {
                Id = id,
                Type = type,
                Address = options.Address,
                KvMount = options.KvMount,
                Namespace = options.Namespace,
                CaBundle = options.CaBundle,
                AllowedPrefixes = options.AllowedPrefixes,
                Auth = parameters.GetSection("Auth").Get<VaultAuthenticationOptions>() ?? new VaultAuthenticationOptions()
            };
            providerOptions.Add(provider.Key, options);
            if (!Uri.TryCreate(options.Address, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
                throw new InvalidOperationException($"SecretProviders entry '{provider.Key}' requires an absolute HTTP(S) Vault address.");
            if (string.IsNullOrWhiteSpace(options.KvMount))
                throw new InvalidOperationException($"SecretProviders entry '{provider.Key}' requires a KV mount.");
            SecretProviderConfigurationValidator.ValidateAuthentication(provider.Key, options.Auth);

            var name = $"secret-provider:{id}";
            var roots = new System.Security.Cryptography.X509Certificates.X509Certificate2Collection();
            if (!string.IsNullOrWhiteSpace(options.CaBundle))
                roots = VaultCertificateValidation.LoadBundleOrPath(options.CaBundle);
            services.AddHttpClient(name, client => client.Timeout = TimeSpan.FromSeconds(15))
                .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                    SslOptions = new SslClientAuthenticationOptions
                    {
                        RemoteCertificateValidationCallback = sp.GetRequiredService<CertificateRejectionAlertReporter>()
                            .Wrap(name, sp.GetRequiredService<HostTlsTrust>().WithRoots(roots).ValidationCallback),
                    }.WithoutSessionResumption()
                });
            services.AddSingleton<ISecretProvider>(sp => new VaultSecretProvider(options,
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(name)));
            services.AddHealthChecks().Add(new HealthCheckRegistration($"secret-provider-{id}", sp =>
            {
                var registry = sp.GetRequiredService<ISecretProviderRegistry>();
                if (!registry.TryGet(id, out var registered))
                    throw new InvalidOperationException($"Secret provider '{id}' is missing from the startup registry.");
                return new SecretProviderHealthCheck(registered, sp.GetRequiredService<SecretProviderHealthSnapshot>(),
                    sp.GetRequiredService<TimeProvider>());
            }, HealthStatus.Degraded, ["degraded"]));
        }
        services.AddSingleton<IReadOnlyDictionary<string, VaultProviderOptions>>(providerOptions);
        services.AddSingleton<SecretProviderHealthSnapshot>();
        services.AddHostedService<SecretProviderHealthRefreshHostedService>();
        services.AddSingleton<ISecretProviderRegistry, SecretProviderRegistry>();
        services.AddSingleton<SecretResolver>();
        services.Configure<SecretReferenceOptions>(configuration.GetSection(SecretReferenceOptions.SectionName));
        services.AddSingleton<ISecretResolutionFailureAuditor, SecretResolutionFailureAuditor>();
        services.AddSingleton<CachedSecretResolver>(sp => new CachedSecretResolver(
            sp.GetRequiredService<SecretResolver>(),
            sp.GetRequiredService<IKnownSecretRegistry>(),
            sp.GetRequiredService<ISecretResolutionFailureAuditor>()));
        services.AddSingleton<ISecretResolver>(sp => sp.GetRequiredService<CachedSecretResolver>());
        services.AddSingleton<ISecretRefreshHost, ScopedSecretRefreshHost>();
        services.AddSingleton<SecretReferenceRefreshService>();
        services.AddSingleton<ISecretReferenceRefreshService>(sp => sp.GetRequiredService<SecretReferenceRefreshService>());
        services.AddReeveJob<SecretReferenceRefreshService>(SecretReferenceRefreshService.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddHostedService<VaultAuthenticationMaintenanceService>();
        services.AddHostedService<SecretReferenceStartupDiagnosticsService>();
    }
}
