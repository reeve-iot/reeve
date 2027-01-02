using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Application.Widgets;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Widgets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class RepositoryCredentialAssignmentTests : IDisposable
{
    private static readonly Guid Actor = Guid.NewGuid();

    private sealed class NullRecorder : IBlockedEgressRecorder
    {
        public void Record(BlockedEgressSignal signal) { }
    }

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options);

    public void Dispose() => db.Dispose();

    private static RepositoryHostPolicy HostPolicy() =>
        new(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["registry.example.org", "github.com"] }));

    private static SsrfGuard Guard() =>
        Reeve.Infrastructure.Tests.Security.TestEgressAllowlistProvider.GuardWith(
            new Reeve.Infrastructure.Tests.Security.TestAllowlist { AllowedHosts = ["github.com"] });

    private WidgetRepositoryService Widgets() => new(
        db, Substitute.For<IAuditWriter>(), new FixedClock(), httpClientFactory: null!, objectStorageProvider: null!, HostPolicy(),
        credentialStore: null!, ociClient: null!, Guard(), new NullRecorder(), Substitute.For<IFeatureConfig<IndexesConfig>>(),
        Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), host: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private BlueprintRepositoryService Blueprints() => new(
        db, workflowDb: null!, settlements: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, Substitute.For<IAuditWriter>(), new FixedClock(), httpClientFactory: null!,
        bindingValidator: null!, options: null!, objectStorageProvider: null!, authorizationService: null!,
        HostPolicy(), credentialStore: null!, Guard(), new NullRecorder(),
        scopeFactory: null!, Substitute.For<IFeatureConfig<IndexesConfig>>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, blockRegistry: null!, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance, expressionNames: null!);

    public static TheoryData<Guid> Unassignable => new()
    {
        ManagedIndexIdentity.CredentialId("acme"),
        Guid.NewGuid(),
    };

    [Theory]
    [MemberData(nameof(Unassignable))]
    public async Task A_widget_repository_cannot_carry_a_managed_derived_or_an_unknown_credential(Guid credentialId)
    {
        var add = () => Widgets().AddRepositoryAsync(Actor,
            new AddWidgetRepositoryRequest("w", "registry.example.org/acme/widgets", "main", "Community", credentialId, Provider: "Oci"));

        (await add.Should().ThrowAsync<InvalidWidgetRepositoryUrlException>()).Which.Reason
            .Should().Be(RepositoryAuthorization.UnassignableCredentialReason);
        (await db.WidgetRepositories.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Unassignable))]
    public async Task A_blueprint_repository_cannot_carry_a_managed_derived_or_an_unknown_credential(Guid credentialId)
    {
        var add = () => Blueprints().AddRepositoryAsync(Actor,
            new AddBlueprintRepositoryRequest("bp", "https://github.com/acme/blueprints", "main", "Community", CredentialId: credentialId));

        (await add.Should().ThrowAsync<InvalidBlueprintRepositoryUrlException>()).Which.Reason
            .Should().Be(RepositoryAuthorization.UnassignableCredentialReason);
        (await db.BlueprintRepositories.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_stored_credential_is_still_assignable_to_a_widget_repository()
    {
        var stored = new RepositoryCredential(Guid.NewGuid(), "registry.example.org", "Registry", "encrypted", Actor, DateTimeOffset.UnixEpoch);
        db.RepositoryCredentials.Add(stored);
        await db.SaveChangesAsync();

        var created = await Widgets().AddRepositoryAsync(Actor,
            new AddWidgetRepositoryRequest("w", "registry.example.org/acme/widgets", "main", "Community", stored.Id, Provider: "Oci"));

        created.CredentialId.Should().Be(stored.Id);
    }
}
