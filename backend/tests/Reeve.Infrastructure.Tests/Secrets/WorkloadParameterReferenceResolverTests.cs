using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Secrets;
using Reeve.Workloads.Abstractions.Providers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class WorkloadParameterReferenceResolverTests
{
    [Fact]
    public async Task Resolution_failure_is_audited_once_until_a_success_then_a_new_failure_is_audited()
    {
        var audit = Substitute.For<IAuditWriteConfirmation>();
        audit.TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        var services = new ServiceCollection();
        services.AddSingleton(audit);
        using var provider = services.BuildServiceProvider();
        var auditor = new SecretResolutionFailureAuditor(provider.GetRequiredService<IServiceScopeFactory>());
        var providerResolver = Substitute.For<ISecretResolver>();
        providerResolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => throw new SecretProviderException(SecretProviderFailureKind.NotFound, "no value"));
        var resolver = new CachedSecretResolver(providerResolver, new KnownSecretRegistry(), auditor);
        var workloadResolver = new WorkloadParameterReferenceResolver(resolver);
        const string reference = "ref:ref:path#password";

        await workloadResolver.ResolveAsync(reference);
        await workloadResolver.ResolveAsync(reference);
        await resolver.RefreshAsync(["ref:path#password"]);
        await audit.Received(1).TryWriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "secrets.resolve_failed"
            && System.Text.Json.JsonSerializer.Serialize(entry.Metadata).Contains("ref:path#password")
            && !System.Text.Json.JsonSerializer.Serialize(entry.Metadata).Contains("no value")), Arg.Any<CancellationToken>());

        providerResolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(new SecretValue("value")));
        await workloadResolver.ResolveAsync(reference);
        resolver.RetainReferences(new HashSet<string>(StringComparer.Ordinal));
        providerResolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => throw new SecretProviderException(SecretProviderFailureKind.NotFound, "no value"));
        await workloadResolver.ResolveAsync(reference);
        await audit.Received(2).TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("ref:vault:home/key#password", false)]
    [InlineData("ref:vault:home/key#password@3", true)]
    public async Task Successful_resolution_reports_the_value_and_pin_state(string reference, bool pinned)
    {
        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new SecretValue("resolved-secret", "3"));
        var result = await new WorkloadParameterReferenceResolver(new CachedSecretResolver(resolver, new KnownSecretRegistry(), new NullSecretResolutionFailureAuditor())).ResolveAsync(reference);
        result.Should().BeOfType<WorkloadReferenceResolution.Success>()
            .Which.Should().Be(new WorkloadReferenceResolution.Success("resolved-secret", pinned));
    }

    [Theory]
    [InlineData(SecretProviderFailureKind.NotFound, WorkloadReferenceFailureKind.NotFound)]
    [InlineData(SecretProviderFailureKind.Destroyed, WorkloadReferenceFailureKind.NotFound)]
    [InlineData(SecretProviderFailureKind.InvalidReference, WorkloadReferenceFailureKind.Unavailable)]
    [InlineData(SecretProviderFailureKind.Forbidden, WorkloadReferenceFailureKind.Forbidden)]
    public async Task Failures_are_nonblank_and_never_include_secret_values(
        SecretProviderFailureKind sourceKind, WorkloadReferenceFailureKind expectedKind)
    {
        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SecretValue>>(_ => throw new SecretProviderException(sourceKind, "provider error with raw-secret"));
        var result = await new WorkloadParameterReferenceResolver(new CachedSecretResolver(resolver, new KnownSecretRegistry(), new NullSecretResolutionFailureAuditor())).ResolveAsync("ref:vault:home/key#password");
        var failure = result.Should().BeOfType<WorkloadReferenceResolution.Failure>().Subject;
        failure.Kind.Should().Be(expectedKind);
        failure.Reason.Should().NotBeNullOrWhiteSpace().And.NotContain("raw-secret");
        if (sourceKind == SecretProviderFailureKind.InvalidReference)
            failure.Reason.Should().Contain(nameof(SecretProviderFailureKind.InvalidReference));
    }
}
