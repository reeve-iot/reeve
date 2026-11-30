using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Security;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintRepositoryServiceCustomRepositoriesTests : IDisposable
{
    private static readonly DeploymentCapabilities Off = DeploymentCapabilities.Off(CapabilitySwitches.CustomRepositories);

    private readonly ReeveDbContext db;
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly System.Net.Http.IHttpClientFactory httpClientFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid customRepoId = Guid.NewGuid();
    private readonly Guid indexRepoId = Guid.NewGuid();

    public BlueprintRepositoryServiceCustomRepositoriesTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        db.BlueprintRepositories.Add(Repository(customRepoId, "custom", ownerIndexId: null));
        db.BlueprintRepositories.Add(Repository(indexRepoId, "index", ownerIndexId: Guid.NewGuid()));
        db.SaveChanges();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(_ => throw new InvalidOperationException("sync reached"));
    }

    public void Dispose() => db.Dispose();

    private BlueprintRepository Repository(Guid id, string name, Guid? ownerIndexId) =>
        new(id, name, $"https://github.com/acme/{name}", "main", "/", null, true, BlueprintTrustLevel.Community,
            actorId, DateTimeOffset.UnixEpoch, ownerIndexId: ownerIndexId);

    private BlueprintRepositoryService CreateService(IDeploymentCapabilities capabilities) => new(
        db: db, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: audit,
        clock: Substitute.For<ISystemClock>(), httpClientFactory: httpClientFactory,
        bindingValidator: null!, options: null!, objectStorageProvider: null!, authorizationService: null!,
        hostPolicy: null!, credentialStore: null!,
        ssrfGuard: TestEgressAllowlistProvider.GuardWith(new TestAllowlist { AllowedHosts = ["allowed.example.com"] }),
        blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
        scopeFactory: BlueprintUnitOfWorkScopes.Serving(() => CreateService(capabilities)), changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
        capabilities: capabilities,
        blockRegistry: null!, syncLocks: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);

    private static async Task AssertSwitchedOffAsync(Func<Task> act) =>
        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be(CapabilitySwitches.CustomRepositories.Capability);

    private static AddBlueprintRepositoryRequest AddRequest() =>
        new("bp", "https://evil.example.com/repo", "main", "Community", RawUrlTemplate: null);

    [Fact]
    public async Task Adding_a_repository_is_refused_while_the_switch_is_off()
    {
        await AssertSwitchedOffAsync(() => CreateService(Off).AddRepositoryAsync(actorId, AddRequest()));

        (await db.BlueprintRepositories.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Adding_a_repository_reaches_the_url_checks_while_the_switch_is_on()
    {
        var act = () => CreateService(DeploymentCapabilities.All).AddRepositoryAsync(actorId, AddRequest());

        await act.Should().ThrowAsync<InvalidBlueprintRepositoryUrlException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Editing_any_repository_is_refused_while_the_switch_is_off(bool indexOwned)
    {
        var id = indexOwned ? indexRepoId : customRepoId;

        await AssertSwitchedOffAsync(() => CreateService(Off).UpdateRepositoryAsync(
            actorId, id, new UpdateBlueprintRepositoryRequest(null, null, null, null, false)));

        (await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == id)).Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Editing_a_repository_works_while_the_switch_is_on()
    {
        await CreateService(DeploymentCapabilities.All).UpdateRepositoryAsync(
            actorId, customRepoId, new UpdateBlueprintRepositoryRequest(null, null, null, null, false));

        (await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == customRepoId)).Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task Removing_a_repository_that_no_index_owns_is_refused_while_the_switch_is_off()
    {
        await AssertSwitchedOffAsync(() => CreateService(Off).DeleteRepositoryAsync(actorId, customRepoId));

        (await db.BlueprintRepositories.AnyAsync(r => r.Id == customRepoId)).Should().BeTrue();
    }

    [Fact]
    public async Task Removing_a_repository_that_no_index_owns_works_while_the_switch_is_on()
    {
        await CreateService(DeploymentCapabilities.All).DeleteRepositoryAsync(actorId, customRepoId);

        (await db.BlueprintRepositories.AnyAsync(r => r.Id == customRepoId)).Should().BeFalse();
    }

    [Fact]
    public async Task Removing_an_index_repository_stays_open_while_the_switch_is_off()
    {
        await CreateService(Off).DeleteRepositoryAsync(actorId, indexRepoId);

        (await db.BlueprintRepositories.AnyAsync(r => r.Id == indexRepoId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_users_sync_of_a_repository_that_no_index_owns_is_refused_while_the_switch_is_off()
    {
        await AssertSwitchedOffAsync(() => CreateService(Off).SyncRepositoryAsync(actorId, customRepoId));

        httpClientFactory.DidNotReceiveWithAnyArgs().CreateClient(default!);
    }

    [Fact]
    public async Task A_sync_of_a_repository_that_no_index_owns_runs_while_the_switch_is_on()
    {
        var act = () => CreateService(DeploymentCapabilities.All).SyncRepositoryAsync(actorId, customRepoId);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("sync reached");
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

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("sync reached");
    }

    [Fact]
    public async Task The_index_triggered_system_sync_of_a_repository_no_index_owns_runs_while_the_switch_is_off()
    {
        var act = () => CreateService(Off).SyncRepositoryAsync(null, customRepoId, caller: CapabilityCaller.System);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("sync reached");
    }

    [Fact]
    public async Task Listing_repositories_stays_open_while_the_switch_is_off()
    {
        (await CreateService(Off).GetRepositoriesAsync()).Should().HaveCount(2);
    }
}
