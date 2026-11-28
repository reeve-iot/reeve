using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public sealed class SecretResolver(ISecretProviderRegistry registry) : ISecretResolver
{
    public async Task<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default)
        => await ResolveUncachedAsync(reference, cancellationToken).ConfigureAwait(false);

    public async Task<SecretValue> ResolveUncachedAsync(string reference, CancellationToken cancellationToken = default)
    {
        var parsed = SecretReferenceParser.Parse(reference);
        var provider = ValidateProviderReference(registry, parsed);
        return await provider.ReadAsync(parsed.Path, parsed.Key, parsed.Version, cancellationToken);
    }

    public static ISecretProvider ValidateProviderReference(ISecretProviderRegistry registry, SecretReference parsed)
    {
        if (!registry.TryGet(parsed.ProviderId, out var provider))
            throw new SecretProviderException(SecretProviderFailureKind.UnknownProvider, $"Secret provider '{parsed.ProviderId}' is not configured.");
        if (!provider.AllowedPrefixes.Any(prefix => VaultSecretProvider.IsWithinPrefix(parsed.Path, prefix)))
            throw new SecretProviderException(SecretProviderFailureKind.Forbidden,
                $"Secret path '{parsed.Path}' is outside provider '{provider.Id}' allowed prefixes.");
        if (parsed.Version is not null && !provider.SupportsVersions)
            throw new SecretProviderException(SecretProviderFailureKind.InvalidReference, $"Provider '{provider.Id}' does not support pinned versions.");
        return provider;
    }
}
