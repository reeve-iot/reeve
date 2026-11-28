using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Plugins.OAuth;

public static class OAuthSecretReferencePolicy
{
    public static bool IsSubmittedBySecretField(string reference,
        IEnumerable<KeyValuePair<string, object?>> answers, SecretFieldSet fields) =>
        answers.Any(answer => fields.Allows(answer.Key)
            && string.Equals(FlowAnswerValue.AsString(answer.Value), reference, StringComparison.Ordinal));
}
