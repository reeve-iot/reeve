using System.Text;

namespace Reeve.Application.Configuration;

public sealed record OidcProviderConfig(
    Guid Id,
    string Name,
    string Issuer,
    string MetadataAddress,
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string ClientId,
    string? ClientSecret,
    string Scope,
    string CallbackPath,
    bool AutoProvisionUsers,
    bool UseIdpRoles,
    string? RolesClaimName,
    bool TrustEmailForLinking,
    bool SkipTwoFactor)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Id = ").Append(Id).Append(", Name = ").Append(Name);
        return true;
    }
}

public sealed record OidcConfig(bool Enabled, bool DisableLocalLogin, IReadOnlyList<OidcProviderConfig> Providers)
{
    public static OidcConfig Unset { get; } = new(false, false, []);
}
