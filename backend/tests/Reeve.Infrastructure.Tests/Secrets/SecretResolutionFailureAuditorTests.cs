using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Secrets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class SecretResolutionFailureAuditorTests
{
    [Fact]
    public async Task An_older_success_cannot_clear_a_newer_failure()
    {
        var (provider, writer, auditor) = CreateAuditor();
        using (provider)
        {
            const string reference = "vault:home/key#password";
            var olderSuccess = auditor.BeginProviderAttempt(reference);
            var newerFailure = auditor.BeginProviderAttempt(reference);

            auditor.RecordProviderSuccess(reference, olderSuccess);
            await RecordFailureAsync(auditor, reference, newerFailure);

            await writer.Received(1).TryWriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "secrets.resolve_failed"), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task A_failed_audit_write_is_retried_on_the_next_provider_failure()
    {
        var (provider, writer, auditor) = CreateAuditor();
        using (provider)
        {
            writer.TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(false), Task.FromResult(true));
            const string reference = "vault:home/key#password";

            var first = auditor.BeginProviderAttempt(reference);
            await RecordFailureAsync(auditor, reference, first);
            var retry = auditor.BeginProviderAttempt(reference);
            await RecordFailureAsync(auditor, reference, retry);

            await writer.Received(2).TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>());
        }
    }

    private static (ServiceProvider Provider, IAuditWriteConfirmation Writer, SecretResolutionFailureAuditor Auditor) CreateAuditor()
    {
        var writer = Substitute.For<IAuditWriteConfirmation>();
        writer.TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        var services = new ServiceCollection();
        services.AddSingleton(writer);
        var provider = services.BuildServiceProvider();
        return (provider, writer, new SecretResolutionFailureAuditor(provider.GetRequiredService<IServiceScopeFactory>()));
    }

    private static async Task RecordFailureAsync(SecretResolutionFailureAuditor auditor, string reference, long attempt)
    {
        var audit = auditor.RecordProviderFailure(reference, SecretProviderFailureKind.NotFound, attempt);
        if (audit is not null)
            await auditor.WriteProviderFailureAuditAsync(audit, CancellationToken.None);
    }
}
