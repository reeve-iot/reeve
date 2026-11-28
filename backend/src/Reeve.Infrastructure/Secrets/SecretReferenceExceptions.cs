using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public sealed class SecretReferenceRefusedException(SecretProviderFailureKind kind, string message) : ArgumentException(message)
{
    public SecretProviderFailureKind Kind { get; } = kind;

    public static SecretReferenceRefusedException From(SecretProviderException exception) =>
        new(exception.Kind, exception.Kind switch
        {
            SecretProviderFailureKind.UnknownProvider => "A secret reference names a provider that is not configured.",
            SecretProviderFailureKind.Forbidden => "A secret reference is outside its provider's allowed prefixes.",
            SecretProviderFailureKind.NotFound => "The secret a reference names was not found.",
            SecretProviderFailureKind.InvalidReference =>
                "A secret reference is not valid: write ref:<provider>:<path>#<key>, with an optional @<version> the provider supports.",
            _ => "A secret reference was refused.",
        });
}
