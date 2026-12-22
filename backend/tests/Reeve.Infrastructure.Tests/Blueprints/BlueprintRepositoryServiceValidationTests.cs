using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintRepositoryServiceValidationTests : IDisposable
{
    private const string ContentWithRequiredInput =
        """{"name":"x","definitionJson":"{\"nodes\":[],\"connections\":[]}","inputs":[{"name":"threshold","label":"Threshold","required":true,"selector":{"type":"number"}}]}""";

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private readonly IObjectStorageProvider storage = TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid userId = Guid.NewGuid();

    public BlueprintRepositoryServiceValidationTests()
    {
        var entry = new BlueprintCacheEntry(Guid.NewGuid(), repoId, "bp", "1.0.0", "sha256:x", false, DateTimeOffset.UnixEpoch);
        db.BlueprintCacheEntries.Add(entry);
        db.SaveChanges();
        storage.ForCore("blueprint-cache")
            .PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(ContentWithRequiredInput), options: null)
            .GetAwaiter().GetResult();
    }

    public void Dispose() => db.Dispose();

    private BlueprintRepositoryService CreateService() => new(
        db: db, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
        draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: Substitute.For<IAuditWriter>(),
        clock: Substitute.For<ISystemClock>(), httpClientFactory: null!,
        bindingValidator: null!, options: null!, objectStorageProvider: storage, authorizationService: null!,
        hostPolicy: null!, credentialStore: null!, ssrfGuard: null!,
        blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
        scopeFactory: null!, changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
        indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
        capabilities: DeploymentCapabilities.All, blockRegistry: null!, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);

    private Guid SeedUnboundInstallation(bool? workflowEnabled, string blueprintId = "bp")
    {
        var workflowId = Guid.NewGuid();
        var installation = new BlueprintInstallation(
            Guid.NewGuid(), workflowId, repoId, blueprintId, "1.0.0", null, DateTimeOffset.UnixEpoch, userId);
        db.BlueprintInstallations.Add(installation);
        if (workflowEnabled is bool enabled)
            db.WorkflowEnabledStates.Add(new WorkflowEnabledState(workflowId, enabled));
        db.SaveChanges();
        return installation.Id;
    }

    private async Task<(BlueprintInstallation Installation, bool? Enabled)> ReadAsync(Guid installationId)
    {
        var installation = await db.BlueprintInstallations.AsNoTracking().SingleAsync(i => i.Id == installationId);
        var enabled = await db.WorkflowEnabledStates.AsNoTracking()
            .Where(s => s.WorkflowId == installation.WorkflowId).Select(s => (bool?)s.IsEnabled).SingleOrDefaultAsync();
        return (installation, enabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public async Task A_binding_error_switches_an_enabled_workflow_off_and_records_that_it_did(bool? stored)
    {
        var id = SeedUnboundInstallation(stored);

        await CreateService().ValidateAllInstallationsAsync(userId, Guid.Empty);

        var (installation, enabled) = await ReadAsync(id);
        installation.Status.Should().Be(BlueprintInstallationStatus.BindingError);
        installation.WorkflowSwitchedOffByBindingError.Should().BeTrue();
        enabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_binding_error_on_a_workflow_the_user_switched_off_records_that_it_did_not_switch_it_off()
    {
        var id = SeedUnboundInstallation(workflowEnabled: false);

        await CreateService().ValidateAllInstallationsAsync(userId, Guid.Empty);

        var (installation, enabled) = await ReadAsync(id);
        installation.Status.Should().Be(BlueprintInstallationStatus.BindingError);
        installation.WorkflowSwitchedOffByBindingError.Should().BeFalse();
        enabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_blueprint_that_left_the_catalogue_leaves_its_installation_and_workflow_as_they_were()
    {
        var id = SeedUnboundInstallation(workflowEnabled: true, blueprintId: "gone");

        await CreateService().ValidateAllInstallationsAsync(userId, Guid.Empty);

        var (installation, enabled) = await ReadAsync(id);
        installation.Status.Should().Be(BlueprintInstallationStatus.Active);
        enabled.Should().BeTrue();
    }

    [Fact]
    public async Task An_installation_whose_cached_content_has_an_invalid_schema_is_skipped_and_the_others_are_still_checked()
    {
        var broken = new BlueprintCacheEntry(Guid.NewGuid(), repoId, "broken", "1.0.0", "sha256:y", false, DateTimeOffset.UnixEpoch);
        db.BlueprintCacheEntries.Add(broken);
        db.SaveChanges();
        await storage.ForCore("blueprint-cache").PutBytesAsync(broken.ContentKey, Encoding.UTF8.GetBytes(
            """{"name":"x","definitionJson":"{}","inputs":[{"name":"on","label":"On","default":"yes","selector":{"type":"boolean"}}]}"""),
            options: null);
        var brokenId = SeedUnboundInstallation(workflowEnabled: true, blueprintId: "broken");
        var unboundId = SeedUnboundInstallation(workflowEnabled: true);

        await CreateService().ValidateAllInstallationsAsync(userId, Guid.Empty);

        (await ReadAsync(brokenId)).Installation.Status.Should().Be(BlueprintInstallationStatus.Active);
        (await ReadAsync(unboundId)).Installation.Status.Should().Be(BlueprintInstallationStatus.BindingError);
    }
}
