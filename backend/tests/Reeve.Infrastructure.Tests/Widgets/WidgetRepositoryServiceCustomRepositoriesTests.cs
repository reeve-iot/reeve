using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Reeve.Infrastructure.Widgets;
using Reeve.Application.Repositories;
using Reeve.Application.Widgets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Widgets;

public sealed class WidgetRepositoryServiceCustomRepositoriesTests : IDisposable
{
    private static readonly DeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.CustomRepositories);

    private readonly ReeveDbContext db;
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid customRepoId = Guid.NewGuid();
    private readonly Guid indexRepoId = Guid.NewGuid();

    public WidgetRepositoryServiceCustomRepositoriesTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        db.WidgetRepositories.Add(Repository(customRepoId, "custom", ownerIndexId: null));
        db.WidgetRepositories.Add(Repository(indexRepoId, "index", ownerIndexId: Guid.NewGuid()));
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    private WidgetRepository Repository(Guid id, string name, Guid? ownerIndexId) =>
        new(id, name, $"https://github.com/acme/{name}", "main", "/", null, true, WidgetTrustLevel.Community,
            actorId, DateTimeOffset.UnixEpoch, provider: WidgetRepositoryProvider.Oci, ownerIndexId: ownerIndexId);

    private static IOciArtifactClient UnreachableRegistry()
    {
        var client = Substitute.For<IOciArtifactClient>();
        client.ListTagsAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<string>>>(_ => throw new InvalidWidgetManifestException("The registry is unreachable."));
        return client;
    }

    private WidgetRepositoryService CreateService(IDeploymentCapabilities capabilities) => new(
        db: db, auditWriter: audit, clock: Substitute.For<ISystemClock>(), httpClientFactory: null!, objectStorageProvider: null!,
        hostPolicy: null!, credentialStore: null!, ociClient: UnreachableRegistry(),
        ssrfGuard: TestEgressAllowlistProvider.GuardWith(new TestAllowlist { AllowedHosts = ["allowed.example.com"] }),
        blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
        capabilities: capabilities, repositorySyncs: new DirectRepositorySyncs(() => CreateService(capabilities)), host: Reeve.Application.Versioning.HostRuntimeVersion.Current);

    private static async Task AssertSwitchedOffAsync(Func<Task> act) =>
        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be(CapabilitySwitches.CustomRepositories.Capability);

    private static AddWidgetRepositoryRequest AddRequest() =>
        new("w", "https://evil.example.com/repo", "main", "Community", Provider: "Release");

    [Fact]
    public async Task Adding_a_repository_is_refused_while_the_switch_is_off()
    {
        await AssertSwitchedOffAsync(() => CreateService(Off).AddRepositoryAsync(actorId, AddRequest()));

        (await db.WidgetRepositories.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Adding_a_repository_reaches_the_url_checks_while_the_switch_is_on()
    {
        var act = () => CreateService(DeploymentCapabilities.All).AddRepositoryAsync(actorId, AddRequest());

        await act.Should().ThrowAsync<InvalidWidgetRepositoryUrlException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Editing_any_repository_is_refused_while_the_switch_is_off(bool indexOwned)
    {
        var id = indexOwned ? indexRepoId : customRepoId;

        await AssertSwitchedOffAsync(() => CreateService(Off).UpdateRepositoryAsync(
            actorId, id, new UpdateWidgetRepositoryRequest(null, null, null, null, false)));

        (await db.WidgetRepositories.AsNoTracking().SingleAsync(r => r.Id == id)).Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Editing_a_repository_works_while_the_switch_is_on()
    {
        await CreateService(DeploymentCapabilities.All).UpdateRepositoryAsync(
            actorId, customRepoId, new UpdateWidgetRepositoryRequest(null, null, null, null, false));

        (await db.WidgetRepositories.AsNoTracking().SingleAsync(r => r.Id == customRepoId)).Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task Removing_a_repository_that_no_index_owns_is_refused_while_the_switch_is_off()
    {
        await AssertSwitchedOffAsync(() => CreateService(Off).DeleteRepositoryAsync(actorId, customRepoId));

        (await db.WidgetRepositories.AnyAsync(r => r.Id == customRepoId)).Should().BeTrue();
    }

    [Fact]
    public async Task Removing_a_repository_that_no_index_owns_works_while_the_switch_is_on()
    {
        await CreateService(DeploymentCapabilities.All).DeleteRepositoryAsync(actorId, customRepoId);

        (await db.WidgetRepositories.AnyAsync(r => r.Id == customRepoId)).Should().BeFalse();
    }

    [Fact]
    public async Task Removing_an_index_repository_stays_open_while_the_switch_is_off()
    {
        await CreateService(Off).DeleteRepositoryAsync(actorId, indexRepoId);

        (await db.WidgetRepositories.AnyAsync(r => r.Id == indexRepoId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_users_sync_of_a_repository_that_no_index_owns_is_refused_while_the_switch_is_off()
    {
        await AssertSwitchedOffAsync(() => CreateService(Off).SyncRepositoryAsync(actorId, customRepoId));

        (await db.WidgetRepositories.AsNoTracking().SingleAsync(r => r.Id == customRepoId)).LastSyncStatus
            .Should().Be(WidgetSyncStatus.Success, "the refused sync never started");
    }

    [Fact]
    public async Task A_sync_of_a_repository_that_no_index_owns_runs_while_the_switch_is_on()
    {
        var act = () => CreateService(DeploymentCapabilities.All).SyncRepositoryAsync(actorId, customRepoId);

        await act.Should().ThrowAsync<RepositorySyncFailedException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_index_repository_syncs_for_a_user_and_for_the_system_while_the_switch_is_off(bool systemCaller)
    {
        var service = CreateService(Off);

        var act = () => systemCaller
            ? service.SyncRepositoryAsync(null, indexRepoId, caller: CapabilityCaller.System)
            : service.SyncRepositoryAsync(actorId, indexRepoId);

        await act.Should().ThrowAsync<RepositorySyncFailedException>();
    }

    [Fact]
    public async Task The_index_triggered_system_sync_of_a_repository_no_index_owns_runs_while_the_switch_is_off()
    {
        var act = () => CreateService(Off).SyncRepositoryAsync(null, customRepoId, caller: CapabilityCaller.System);

        await act.Should().ThrowAsync<RepositorySyncFailedException>();
    }

    [Fact]
    public async Task Listing_repositories_stays_open_while_the_switch_is_off()
    {
        (await CreateService(Off).GetRepositoriesAsync()).Should().HaveCount(2);
    }
}
