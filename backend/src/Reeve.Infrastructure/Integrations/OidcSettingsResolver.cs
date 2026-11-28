using System.Collections.Concurrent;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;

namespace Reeve.Infrastructure.Integrations;

public sealed class OidcSettingsResolver(
    IDataProtectionProvider dataProtectionProvider,
    ILogger logger,
    IKnownSecretRegistry knownSecrets)
{
    internal const string ProtectedPrefix = "enc:";
    private static readonly ConcurrentDictionary<Guid, byte> WarnedUnreadableProviders = new();

    private readonly IDataProtectionProvider dataProtectionProvider = dataProtectionProvider
        ?? throw new InvalidOperationException("Data protection must be configured before integration settings can be used.");
    private IDataProtector? dataProtector;

    private IDataProtector DataProtector => dataProtector ??= dataProtectionProvider.CreateProtector("Reeve.Integrations.Settings");

    internal IntegrationSettingsStore.StoredOidcSettings Resolve(IntegrationSettingsStore.StoredOidcSettings value) =>
        new(
            value.Enabled,
            value.DisableLocalLogin,
            value.Providers.Select(provider => provider with
            {
                ClientSecret = UnprotectClientSecret(provider),
                MetadataAddress = IntegrationSettingsStore.NormalizeMetadataAddress(provider.Issuer, provider.MetadataAddress)
            }).ToArray());

    internal static OidcConfig ToConfig(IntegrationSettingsStore.StoredOidcSettings settings) =>
        new(settings.Enabled, settings.DisableLocalLogin, settings.Providers.Select(provider => new OidcProviderConfig(
            provider.Id, provider.Name, provider.Issuer, provider.MetadataAddress, provider.AuthorizationEndpoint,
            provider.TokenEndpoint, provider.ClientId, provider.ClientSecret, provider.Scope, provider.CallbackPath,
            provider.AutoProvisionUsers, provider.UseIdpRoles, provider.RolesClaimName, provider.TrustEmailForLinking,
            provider.SkipTwoFactor)).ToArray());

    private string? UnprotectClientSecret(IntegrationSettingsStore.StoredOidcProvider provider)
    {
        var normalized = IntegrationSettingsStore.NormalizeOptional(provider.ClientSecret);
        if (normalized is null || !normalized.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
        {
            WarnedUnreadableProviders.TryRemove(provider.Id, out _);
            return normalized;
        }

        var payload = normalized[ProtectedPrefix.Length..];
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            var secret = DataProtector.Unprotect(payload);
            knownSecrets.Register($"oidc:{provider.Id:D}:client-secret", secret);
            WarnedUnreadableProviders.TryRemove(provider.Id, out _);
            return secret;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            if (WarnedUnreadableProviders.TryAdd(provider.Id, 0))
            {
                logger.LogWarning("The OIDC client secret of provider {ProviderName} ({ProviderId}) cannot be decrypted, so sign-in through it fails until the secret is re-entered or the data-protection key ring is restored.", provider.Name, provider.Id);
            }
            return null;
        }
    }
}
