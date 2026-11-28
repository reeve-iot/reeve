using Reeve.Application.Secrets;
using Reeve.Workloads.Abstractions.Providers;

namespace Reeve.Infrastructure.Secrets;

public sealed class WorkloadParameterReferenceResolver(CachedSecretResolver resolver)
    : IWorkloadParameterReferenceResolver
{
    public async ValueTask<WorkloadReferenceResolution> ResolveAsync(
        string reference, CancellationToken cancellationToken = default)
    {
        try
        {
            var storedReference = SecretReferenceParser.IsReference(reference) ? reference : "ref:" + reference;
            var parsed = SecretReferenceParser.ParseReference(storedReference);
            var value = await resolver.ResolveForWorkloadAsync(reference.StartsWith("ref:", StringComparison.Ordinal)
                ? reference[4..]
                : reference, cancellationToken).ConfigureAwait(false);
            return new WorkloadReferenceResolution.Success(value.Value.Value, parsed.Version is not null);
        }
        catch (SecretProviderException exception)
        {
            var kind = exception.Kind switch
            {
                SecretProviderFailureKind.NotFound => WorkloadReferenceFailureKind.NotFound,
                SecretProviderFailureKind.Forbidden => WorkloadReferenceFailureKind.Forbidden,
                SecretProviderFailureKind.UnknownProvider => WorkloadReferenceFailureKind.UnknownProvider,
                SecretProviderFailureKind.Destroyed => WorkloadReferenceFailureKind.NotFound,
                _ => WorkloadReferenceFailureKind.Unavailable,
            };
            return new WorkloadReferenceResolution.Failure(kind,
                $"Reference '{reference}' could not be resolved ({exception.Kind}).");
        }
    }
}
