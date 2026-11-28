using Microsoft.Extensions.Configuration;
using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public static class SecretProviderConfigurationValidator
{
    public static void ValidateId(string entry, string id, ISet<string> seenIds)
    {
        if (id.Length == 0 || id.Any(character => !(character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new InvalidOperationException($"SecretProviders entry '{entry}' has invalid id '{id}'; use lowercase letters, digits, and hyphens.");
        if (!seenIds.Add(id))
            throw new InvalidOperationException($"SecretProviders entry '{entry}' duplicates provider id '{id}'.");
    }

    public static void RejectReferences(string entry, IConfigurationSection parameters)
    {
        var referenceKey = parameters.AsEnumerable().FirstOrDefault(pair => pair.Key.EndsWith("_REF", StringComparison.OrdinalIgnoreCase));
        if (referenceKey.Key is not null)
            throw new InvalidOperationException($"Secret provider parameter '{referenceKey.Key}' in '{entry}' cannot use _REF.");
    }

    public static void ValidateAuthentication(string entry, VaultAuthenticationOptions auth)
    {
        var valid = auth.Method.ToLowerInvariant() switch
        {
            "token" => !string.IsNullOrWhiteSpace(auth.Token.File),
            "approle" => !string.IsNullOrWhiteSpace(auth.AppRole.RoleId.File) && !string.IsNullOrWhiteSpace(auth.AppRole.SecretId.File),
            "kubernetes" => !string.IsNullOrWhiteSpace(auth.Kubernetes.Role) &&
                !string.IsNullOrWhiteSpace(auth.Kubernetes.Audience) && !string.IsNullOrWhiteSpace(auth.Kubernetes.ServiceAccountTokenFile),
            _ => false
        };
        if (!valid)
            throw new InvalidOperationException($"SecretProviders entry '{entry}' has incomplete or unsupported Vault auth configuration for method '{auth.Method}'.");
    }

}
