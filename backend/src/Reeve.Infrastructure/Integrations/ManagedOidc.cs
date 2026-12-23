using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Integrations;

public sealed class ManagedOidcOptions
{
    public const string SectionName = "Oidc";

    public bool Enabled { get; set; }

    public bool DisableLocalLogin { get; set; }

    public List<ManagedOidcProviderOptions> Providers { get; set; } = [];
}

public sealed class ManagedOidcProviderOptions
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Issuer { get; set; }

    public string? MetadataAddress { get; set; }

    public string? AuthorizationEndpoint { get; set; }

    public string? TokenEndpoint { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    public string? Scope { get; set; }

    public string? CallbackPath { get; set; }

    public bool AutoProvisionUsers { get; set; }

    public bool UseIdpRoles { get; set; }

    public string? RolesClaimName { get; set; }

    public bool TrustEmailForLinking { get; set; }

    public bool SkipTwoFactor { get; set; }

    internal string? ClientSecretRefusal { get; set; }
}

public static class ManagedOidc
{
    public const int MaxNameLength = 200;

    public const int MaxUrlLength = 2048;

    public const int MaxClientIdLength = 256;

    public const int MaxClientSecretLength = 512;

    public const int MaxScopeLength = 256;

    public const int MaxRolesClaimNameLength = 256;

    public const string DefaultScope = "openid profile email";

    public const string DefaultCallbackPath = "/oidc/callback";

    public const string SecretSuffix = "client-secret";

    public static ManagedFeatureBinding<ManagedOidcOptions, OidcConfig> Binding { get; } = new(
        ManagedOidcOptions.SectionName,
        Validate,
        Build,
        services =>
        {
            var secrets = services.GetRequiredService<IKnownSecretRegistry>();
            var cache = services.GetRequiredService<IMemoryCache>();
            var localLogin = services.GetRequiredService<ManagedOidcLocalLogin>();
            OidcConfig? previous = null;
            return config =>
            {
                foreach (var provider in config.Providers.Where(provider => provider.ClientSecret is not null))
                    secrets.Register($"managed-oidc:{provider.Id:D}:{SecretSuffix}", provider.ClientSecret!);
                foreach (var address in SignInConfigGroup.ChangedAddresses(previous, config))
                    OidcBackchannelClient.ForgetConfiguration(cache, address);
                previous = config;
                localLogin.Changed(config);
            };
        },
        Bind);

    public static IServiceCollection AddOidcFeatureConfig(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ManagedOidcLocalLogin>();
        if (ManagedSections.IsPresent(configuration, ManagedOidcOptions.SectionName))
            services.AddHostedService<ManagedOidcLocalLoginMonitor>();
        return services.AddFeatureConfig(FeatureKeys.Oidc, configuration, Binding);
    }

    public static IReadOnlyList<string> Validate(ManagedOidcOptions options)
    {
        var problems = new List<string>();
        var ids = new HashSet<Guid>();
        for (var position = 0; position < options.Providers.Count; position++)
        {
            ValidateProvider(options.Providers[position], position, ids, problems);
        }

        if (options.DisableLocalLogin && !options.Enabled)
            problems.Add("DisableLocalLogin requires Enabled");
        else if (options.Enabled && options.Providers.Count == 0)
            problems.Add("Enabled requires at least one provider");

        return problems;
    }

    private static void ValidateProvider(ManagedOidcProviderOptions provider, int position, HashSet<Guid> ids, List<string> problems)
    {
        var at = $"Providers:{position}";
        if (!Guid.TryParse(provider.Id?.Trim(), out var id) || id == Guid.Empty)
            problems.Add($"{at}:Id must be a GUID that stays the same for this provider");
        else if (!ids.Add(id))
            problems.Add($"{at}:Id is declared more than once");

        Required(provider.Name, $"{at}:Name", MaxNameLength, problems);
        if (!IsHttpUrl(provider.Issuer?.Trim()))
            problems.Add($"{at}:Issuer must be an absolute http or https URL");
        else if (provider.Issuer!.Trim().Length > MaxUrlLength)
            problems.Add($"{at}:Issuer is longer than {MaxUrlLength} characters");
        Optional(provider.MetadataAddress, $"{at}:MetadataAddress", MaxUrlLength, problems);
        Required(provider.AuthorizationEndpoint, $"{at}:AuthorizationEndpoint", MaxUrlLength, problems);
        Required(provider.TokenEndpoint, $"{at}:TokenEndpoint", MaxUrlLength, problems);
        Required(provider.ClientId, $"{at}:ClientId", MaxClientIdLength, problems);
        Optional(provider.Scope, $"{at}:Scope", MaxScopeLength, problems);
        Optional(provider.CallbackPath, $"{at}:CallbackPath", MaxUrlLength, problems);
        Optional(provider.RolesClaimName, $"{at}:RolesClaimName", MaxRolesClaimNameLength, problems);

        if (provider.ClientSecretRefusal is { } refusal) problems.Add(refusal);
        else if (string.IsNullOrWhiteSpace(provider.ClientSecret))
            problems.Add($"{at}:ClientSecret is required; declare one of ClientSecret, ClientSecret_FILE and ClientSecret_REF");
        else if (provider.ClientSecret.Length > MaxClientSecretLength)
            problems.Add($"{at}:ClientSecret is longer than {MaxClientSecretLength} characters");
    }

    public static OidcConfig Build(ManagedOidcOptions options) => new(
        options.Enabled,
        options.DisableLocalLogin,
        options.Providers.Select(provider =>
        {
            var issuer = provider.Issuer!.Trim();
            return new OidcProviderConfig(
                Guid.Parse(provider.Id!.Trim()),
                provider.Name!.Trim(),
                issuer,
                IntegrationSettingsStore.NormalizeMetadataAddress(issuer, provider.MetadataAddress),
                provider.AuthorizationEndpoint!.Trim(),
                provider.TokenEndpoint!.Trim(),
                provider.ClientId!.Trim(),
                provider.ClientSecret!.Trim(),
                string.IsNullOrWhiteSpace(provider.Scope) ? DefaultScope : provider.Scope.Trim(),
                string.IsNullOrWhiteSpace(provider.CallbackPath) ? DefaultCallbackPath : provider.CallbackPath.Trim(),
                provider.AutoProvisionUsers,
                provider.UseIdpRoles,
                string.IsNullOrWhiteSpace(provider.RolesClaimName) ? null : provider.RolesClaimName.Trim(),
                provider.TrustEmailForLinking,
                provider.SkipTwoFactor);
        }).ToArray());

    internal static ManagedOidcOptions Bind(IConfigurationSection section, ManagedSecretBindings secrets)
    {
        var options = section.Get<ManagedOidcOptions>() ?? new ManagedOidcOptions();
        var items = section.GetSection(nameof(ManagedOidcOptions.Providers)).GetChildren().ToList();
        options.Providers = items.Select(item => item.Get<ManagedOidcProviderOptions>() ?? new ManagedOidcProviderOptions()).ToList();
        for (var position = 0; position < items.Count; position++)
        {
            var provider = options.Providers[position];
            var secret = secrets.Resolve(FeatureKeys.Oidc, provider.Id, nameof(ManagedOidcProviderOptions.ClientSecret), items[position]);
            provider.ClientSecret = secret.Value;
            provider.ClientSecretRefusal = secret.Refusal;
        }

        return options;
    }

    private static void Required(string? value, string at, int max, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(value)) problems.Add($"{at} is required");
        else if (value.Trim().Length > max) problems.Add($"{at} is longer than {max} characters");
        else if (value.Any(char.IsControl)) problems.Add($"{at} must not contain control characters");
    }

    private static void Optional(string? value, string at, int max, List<string> problems)
    {
        if (value is null) return;
        if (value.Trim().Length > max) problems.Add($"{at} is longer than {max} characters");
        else if (value.Any(char.IsControl)) problems.Add($"{at} must not contain control characters");
    }

    private static bool IsHttpUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}
