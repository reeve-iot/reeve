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
        new(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["registry.example.org", "github.com", "gitlab.example.org"] }));

    private static SsrfGuard Guard() =>
        Reeve.Infrastructure.Tests.Security.TestEgressAllowlistProvider.GuardWith(
            new Reeve.Infrastructure.Tests.Security.TestAllowlist { AllowedHosts = ["github.com", "gitlab.example.org", "gitlab.other.example"] });

    private WidgetRepositoryService Widgets() => new(
        db, Substitute.For<IAuditWriter>(), new FixedClock(), httpClientFactory: null!, objectStorageProvider: null!, HostPolicy(),
        credentialStore: null!, ociClient: null!, Guard(), new NullRecorder(), Substitute.For<IFeatureConfig<IndexesConfig>>(),
        Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

    private BlueprintRepositoryService Blueprints() => new(
        db, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, Substitute.For<IAuditWriter>(), new FixedClock(), httpClientFactory: null!,
        bindingValidator: null!, options: null!, objectStorageProvider: null!, authorizationService: null!,
        HostPolicy(), credentialStore: null!, Guard(), new NullRecorder(),
        scopeFactory: null!, Substitute.For<Reeve.Cluster.IChangeLog>(), Substitute.For<IFeatureConfig<IndexesConfig>>(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, blockRegistry: null!, syncLocks: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);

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

    [Theory]
    [InlineData("GitLab.Example.Org", true)]
    [InlineData("https://gitlab.example.org/", true)]
    [InlineData("gitlab.example.org:8443", false)]
    [InlineData("gitlab.com", false)]
    public async Task A_blueprint_credential_is_assignable_only_inside_its_scope(string host, bool allowed)
    {
        var credential = new RepositoryCredential(Guid.NewGuid(), host, "GitLab", "encrypted", Actor, DateTimeOffset.UnixEpoch);
        db.RepositoryCredentials.Add(credential);
        await db.SaveChangesAsync();

        var add = () => Blueprints().AddRepositoryAsync(Actor,
            new AddBlueprintRepositoryRequest("bp", "https://gitlab.example.org/acme/bp", "main", "Community", CredentialId: credential.Id));

        if (allowed)
            (await add()).CredentialId.Should().Be(credential.Id);
        else
            (await add.Should().ThrowAsync<InvalidBlueprintRepositoryUrlException>()).Which.Reason
                .Should().Be(Reeve.Application.Repositories.RepositoryCredentialOutOfScopeException.ReasonCode);

        (await db.BlueprintRepositories.AnyAsync()).Should().Be(allowed);
    }

    [Theory]
    [InlineData("registry.example.org", true)]
    [InlineData("registry.example.org:5000", false)]
    [InlineData("ghcr.io", false)]
    public async Task A_widget_credential_is_assignable_only_to_the_registry_its_scope_names(string host, bool allowed)
    {
        var credential = new RepositoryCredential(Guid.NewGuid(), host, "Registry", "encrypted", Actor, DateTimeOffset.UnixEpoch);
        db.RepositoryCredentials.Add(credential);
        await db.SaveChangesAsync();

        var add = () => Widgets().AddRepositoryAsync(Actor,
            new AddWidgetRepositoryRequest("w", "registry.example.org/acme/widgets", "main", "Community", credential.Id, Provider: "Oci"));

        if (allowed)
            (await add()).CredentialId.Should().Be(credential.Id);
        else
            (await add.Should().ThrowAsync<InvalidWidgetRepositoryUrlException>()).Which.Reason
                .Should().Be(Reeve.Application.Repositories.RepositoryCredentialOutOfScopeException.ReasonCode);
        (await db.WidgetRepositories.AnyAsync()).Should().Be(allowed);
    }

    [Fact]
    public async Task An_approved_raw_template_does_not_admit_an_unapproved_revision_host()
    {
        var add = () => Blueprints().AddRepositoryAsync(Actor,
            new AddBlueprintRepositoryRequest("bp", "https://gitlab.other.example/acme/bp", "main", "Community",
                RawUrlTemplate: "https://github.com/acme/bp/{branch}/{path}"));

        await add.Should().ThrowAsync<InvalidBlueprintRepositoryUrlException>();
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
