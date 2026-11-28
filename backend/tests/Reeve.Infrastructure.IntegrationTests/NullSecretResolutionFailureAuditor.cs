using Reeve.Application.Secrets;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class NullSecretResolutionFailureAuditor : ISecretResolutionFailureAuditor
{
    public long BeginProviderAttempt(string reference) => 0;
    public SecretResolutionFailureAudit? RecordProviderFailure(string reference, SecretProviderFailureKind kind, long attempt) => null;
    public Task WriteProviderFailureAuditAsync(SecretResolutionFailureAudit audit, CancellationToken cancellationToken) => Task.CompletedTask;
    public void RecordProviderSuccess(string reference, long attempt) { }
}
