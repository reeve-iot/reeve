using System.Security.Cryptography;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Blueprints;
using Reeve.Application.Repositories;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using ReeveWorkflow.Blocks;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class BlueprintValidationScanOrderingTests
{
    private static readonly Guid OwnerUserId = Guid.NewGuid();

    private sealed class SimulatedScanCrashException : Exception;

    private static async Task<bool> WorkflowRunsAsync(ReeveDbContext db, CancellationToken cancellationToken = default) =>
        !await db.WorkflowEnabledStates.AsNoTracking().AnyAsync(state => !state.IsEnabled, cancellationToken);

    private sealed class CrashAfterAuditWriter(IAuditWriter inner, string connectionString) : IAuditWriter
    {
        public bool Sampled { get; private set; }

        public bool WorkflowStillEnabled { get; private set; }

        public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(entry, cancellationToken);

            using var observer = new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options);
            WorkflowStillEnabled = await WorkflowRunsAsync(observer, cancellationToken);
            Sampled = true;

            throw new SimulatedScanCrashException();
        }
    }

    [Fact]
    public async Task Scan_disables_the_workflow_before_the_binding_error_mark_becomes_durable()
    {
        const string TestName = nameof(Scan_disables_the_workflow_before_the_binding_error_mark_becomes_durable);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(TestName);

        using var db = await TestDbContextFactory.CreateAsync(TestName);
        using var storageDb = OpenSecondContext(connectionString);
        var provider = BuildProvider(storageDb);
        var clock = new TestClock(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));

        var audit = new CrashAfterAuditWriter(
            new AuditWriter(db, clock, NullLogger<AuditWriter>.Instance), connectionString);

        await SeedInstallationWithBrokenBindingsAsync(db, provider, clock);

        var act = async () => await BuildService(db, provider, audit, clock)
            .ValidateAllInstallationsAsync(OwnerUserId, Guid.Empty);

        await act.Should().ThrowAsync<SimulatedScanCrashException>(
            "the scan is faulted at the audit write so the state at that instant can be inspected");

        db.ClearBoth();
        var status = await db.BlueprintInstallations.AsNoTracking().Select(i => i.Status).FirstAsync();
        var enabled = await WorkflowRunsAsync(db);

        using var scope = new AssertionScope();

        audit.Sampled.Should().BeTrue("the scan must have reached the binding-error audit write");

        audit.WorkflowStillEnabled.Should().BeFalse(
            "the workflow disable must already be committed when the binding-error audit row lands — the audit " +
            "write saves the scan's own context, so any mark staged before it becomes durable at that instant");

        (status == BlueprintInstallationStatus.BindingError && enabled).Should().BeFalse(
            "a crash must never leave an installation marked BindingError (hence skipped by every later scan) " +
            "while its workflow is still enabled and firing — that state is self-perpetuating, not self-healing");
    }

    [Fact]
    public async Task Scan_marks_the_installation_and_audits_it_when_it_completes()
    {
        const string TestName = nameof(Scan_marks_the_installation_and_audits_it_when_it_completes);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(TestName);

        using var db = await TestDbContextFactory.CreateAsync(TestName);
        using var storageDb = OpenSecondContext(connectionString);
        var provider = BuildProvider(storageDb);
        var clock = new TestClock(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));

        var audit = new AuditWriter(db, clock, NullLogger<AuditWriter>.Instance);

        await SeedInstallationWithBrokenBindingsAsync(db, provider, clock);

        await BuildService(db, provider, audit, clock).ValidateAllInstallationsAsync(OwnerUserId, Guid.Empty);

        db.ClearBoth();
        var status = await db.BlueprintInstallations.AsNoTracking().Select(i => i.Status).FirstAsync();
        status.Should().Be(BlueprintInstallationStatus.BindingError,
            "a completed scan must still mark the installation, whatever order the two saves run in");

        var enabled = await WorkflowRunsAsync(db);
        enabled.Should().BeFalse("a completed scan must leave the broken blueprint's workflow disabled");

        var audited = await db.AuditEntries.AsNoTracking()
            .AnyAsync(a => a.EventType == "blueprint.installation.binding-error-detected");
        audited.Should().BeTrue(
            "deferring the audit write past the disable must not drop it — the operator still needs the row");
    }

    private static async Task SeedInstallationWithBrokenBindingsAsync(
        ReeveDbContext db, IObjectStorageProvider provider, TestClock clock)
    {
        var repo = await SeedRepositoryAsync(db);
        var content = BlueprintContentWithThreshold("scan-node");
        await SeedCacheEntryAsync(db, provider, repo.Id, "scan-bp", "1.0.0", content);

        var setupAudit = Substitute.For<IAuditWriter>();
        var installResponse = await BuildService(db, provider, setupAudit, clock).InstallBlueprintAsync(
            OwnerUserId, Guid.Empty, repo.Id, "scan-bp",
            new InstallBlueprintWithInputsRequest(
                "1.0.0",
                new Dictionary<string, object?> { ["threshold"] = 10L },
                NewName: null,
                FolderId: null),
            approveScripts: false);

        db.ClearBoth();
        var enabledState = await db.WorkflowEnabledStates.FirstOrDefaultAsync(state => state.WorkflowId == installResponse.WorkflowId);
        if (enabledState is null)
            db.WorkflowEnabledStates.Add(new WorkflowEnabledState(installResponse.WorkflowId, true));
        else
            enabledState.SetEnabled(true);

        var installation = await db.BlueprintInstallations.FirstAsync(i => i.WorkflowId == installResponse.WorkflowId);
        installation.UpdateBindings("{}", installation.SourceVersion);
        await db.SaveBothAsync();
        db.ClearBoth();

        (await WorkflowRunsAsync(db)).Should().BeTrue(
            "the seeded workflow must be enabled before the scan runs");
    }

    private static string BlueprintContentWithThreshold(string nodeId)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new
                {
                    id = "start",
                    blockTypeId = "WorkflowInput",
                    position = new { x = -100, y = 0 },
                    configuration = new { },
                },
                new
                {
                    id = nodeId,
                    blockTypeId = "Math",
                    position = new { x = 0, y = 0 },
                    configuration = new { A = 1, B = 2, threshold = "{{input.threshold}}" },
                },
            },
            edges = new[]
            {
                new { id = "e_start", sourceNodeId = "start", targetNodeId = nodeId },
            },
        });

        var export = new
        {
            schemaVersion = "1",
            exportedAtUtc = "2026-05-01T00:00:00+00:00",
            name = "Threshold Blueprint",
            description = (string?)null,
            definitionJson = SeededWorkflow.WellFormed(definition),
            inputParametersJson = (string?)null,
            outputParametersJson = (string?)null,
            inputs = new[]
            {
                new
                {
                    name = "threshold",
                    label = "Threshold",
                    required = true,
                    selector = new { type = "number", min = 0, max = 1000, step = 1 },
                },
            },
        };

        return JsonSerializer.Serialize(export);
    }

    private static async Task<BlueprintRepository> SeedRepositoryAsync(ReeveDbContext db)
    {
        await db.SeedUserAsync(OwnerUserId);
        var repo = new BlueprintRepository(
            Guid.NewGuid(), "Test Repo", "https://github.com/owner/blueprints",
            "main", "/", null, true, BlueprintTrustLevel.Community,
            OwnerUserId, DateTimeOffset.UtcNow);
        db.BlueprintRepositories.Add(repo);
        await db.SaveChangesAsync();
        db.ClearBoth();
        return repo;
    }

    private static async Task SeedCacheEntryAsync(
        ReeveDbContext db, IObjectStorageProvider provider,
        Guid repoId, string blueprintId, string version, string content)
    {
        var now = new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var entry = new BlueprintCacheEntry(
            Guid.NewGuid(), repoId, blueprintId, version,
            ChecksumFor(content), isTampered: false, now);
        db.BlueprintCacheEntries.Add(entry);
        await db.SaveChangesAsync();
        db.ClearBoth();

        var store = provider.ForCore("blueprint-cache");
        await store.PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(content), options: null, CancellationToken.None);
        await store.PutBytesAsync(entry.ManifestKey,
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id = blueprintId, name = blueprintId, version })),
            options: null, CancellationToken.None);
    }

    private static string ChecksumFor(string content) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static ReeveDbContext OpenSecondContext(string connectionString) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options);

    private static BlueprintRepositoryService BuildService(
        ReeveDbContext db, IObjectStorageProvider provider, IAuditWriter audit, ISystemClock clock)
    {
        var entityResolver = Substitute.For<IBlueprintEntityResolver>();
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions()));
        var blockRegistry = new WorkflowBlockRegistry([new MathBlockFactory()], [], true);

        return new BlueprintRepositoryService(
            db, db.WorkflowStore(), Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(),
            WorkflowContextForTests.TransactionFor(db),
            BuildWorkflowService(db, clock, blockRegistry), WorkflowContextForTests.DraftPublisherFor(db, blockRegistry),
            Reeve.Tests.Shared.TestWorkflowEngine.CompilerOver(db.WorkflowStore(), blockRegistry),
            new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blockRegistry, null), audit, clock,
            Substitute.For<IHttpClientFactory>(), new BlueprintBindingValidator(entityResolver),
            Options.Create(new BlueprintsOptions()), provider,
            Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(), hostPolicy,
            Substitute.For<IRepositoryCredentialStore>(),
            new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None),
            Substitute.For<IBlockedEgressRecorder>(), BlueprintAuditScopeFactory.ServingWriter(audit), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(), DeploymentCapabilities.All, blockRegistry, repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);
    }

    private static WorkflowService BuildWorkflowService(
        ReeveDbContext db, ISystemClock clock, WorkflowBlockRegistry blockRegistry)
    {
        var triggerRegistry = new TriggerPluginRegistry([], []);
        return new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blockRegistry), WorkflowContextForTests.CatalogOver(db, blockRegistry), clock, blockRegistry, triggerRegistry, Substitute.For<IAuditWriter>(), modelRevalidator: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(), NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(blockRegistry, null), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), DeploymentCapabilities.All);
    }

    private static IObjectStorageProvider BuildProvider(ReeveDbContext storageDb)
    {
        var encryptor = new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider);
        IObjectStorageBackend backend = new DatabaseObjectStorageBackend(
            storageDb, encryptor, BackendCapReader.CreateForTests());
        return TestObjectStorageProviderHelpers.CreateProvider(backend);
    }
}
