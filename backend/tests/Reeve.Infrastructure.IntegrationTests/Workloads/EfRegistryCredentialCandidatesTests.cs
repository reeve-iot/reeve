using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Workloads;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class EfRegistryCredentialCandidatesTests
{
    private const string RegistryHost = "registry.example.test:5000";
    private static readonly Guid CredentialId = Guid.Parse("0ff1c1a1-0000-4000-8000-000000000001");
    private static readonly Guid Admin = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Only_enabled_oci_repositories_with_a_credential_are_candidates()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginRepositories.Add(Repo($"{RegistryHost}/reeve/usable", CredentialId));
        db.PluginRepositories.Add(Repo($"{RegistryHost}/reeve/disabled", CredentialId, enabled: false));
        db.PluginRepositories.Add(Repo($"{RegistryHost}/reeve/no-cred", credentialId: null));
        db.PluginRepositories.Add(Repo($"{RegistryHost}/reeve/github", CredentialId, provider: PluginRepositoryProvider.GitHub));
        await db.SaveChangesAsync();

        var candidates = await new EfRegistryCredentialCandidates(db).ReadAsync(CancellationToken.None);

        candidates.Should().Equal(new RegistryCredentialCandidate($"{RegistryHost}/reeve/usable", CredentialId));
    }

    [Fact]
    public async Task No_repository_means_no_candidate()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        (await new EfRegistryCredentialCandidates(db).ReadAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Disabled_or_non_oci_or_credential_less_repositories_are_ignored()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginRepositories.Add(Repo($"{RegistryHost}/reeve/disabled", CredentialId, enabled: false));
        db.PluginRepositories.Add(Repo($"{RegistryHost}/reeve/no-cred", credentialId: null));
        db.PluginRepositories.Add(Repo($"{RegistryHost}/reeve/github", CredentialId, provider: PluginRepositoryProvider.GitHub));
        await db.SaveChangesAsync();
        var store = Substitute.For<IRepositoryCredentialStore>();
        store.GetTokenAsync(CredentialId, Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(new RepositoryTokenGrant("glpat-super-secret-token", null));
        var resolver = new WorkloadImageRegistryCredentialResolver(
            new EfRegistryCredentialCandidates(db), store, NullLogger<WorkloadImageRegistryCredentialResolver>.Instance);

        (await resolver.ResolveAsync(RegistryHost)).Should().BeNull();
    }

    private static PluginRepository Repo(
        string slug, Guid? credentialId, bool enabled = true,
        PluginRepositoryProvider provider = PluginRepositoryProvider.Oci)
        => new(
            Guid.NewGuid(), slug, slug, description: null, isEnabled: enabled,
            provider: provider, createdByUserId: Admin, createdAtUtc: Now,
            credentialId: credentialId);
}
