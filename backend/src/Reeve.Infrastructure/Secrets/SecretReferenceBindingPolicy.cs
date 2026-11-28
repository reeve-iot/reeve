using Reeve.Application.Secrets;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Secrets;

public static class SecretReferenceBindingPolicy
{
    public static SecretReference Validate(string value, string fieldName,
        IReadOnlyCollection<PluginConfigField> schema, ISecretProviderRegistry registry,
        IEnumerable<string>? declaredSensitiveFlowFields = null)
    {
        var fields = SecretBearingFields.Of(schema, declaredSensitiveFlowFields);
        if (!fields.Allows(fieldName))
            throw new SecretReferenceRefusedException(SecretProviderFailureKind.InvalidReference,
                $"Field '{fieldName}' is not a password or sensitive field, so it cannot hold a secret reference.");
        return ValidateReference(value, registry);
    }

    public static SecretReference ValidateReference(string value, ISecretProviderRegistry registry)
    {
        try
        {
            var parsed = SecretReferenceParser.ParseReference(value);
            _ = SecretResolver.ValidateProviderReference(registry, parsed);
            return parsed;
        }
        catch (SecretProviderException exception)
        {
            throw SecretReferenceRefusedException.From(exception);
        }
    }
}
