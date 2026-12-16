using System.Net;
using Reeve.Infrastructure.Configuration.Managed;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Blueprints;
using Reeve.Application.Bootstrap;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.IntegrationTests.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Blueprints;

[Collection("InfrastructureIntegration")]
public sealed class BlueprintSyncRejectionAuditTests
{
    private const string RejectedEvent = "blueprint.schema.rejected";

    private static readonly Guid OwnerUserId = Guid.NewGuid();

    [Fact]
    public async Task Periodic_sync_audits_a_schema_invalid_blueprint_durably()
    {
        const string TestName = nameof(Periodic_sync_audits_a_schema_invalid_blueprint_durably);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(TestName);

        using var db = await TestDbContextFactory.CreateAsync(TestName);
        using var storageDb = OpenContext(connectionString);
        using var auditDb = OpenContext(connectionString);

        var repo = await SeedRepositoryAsync(db);
        var handler = HandlerServing("sha-bad-schema", "broken-lights", ContentWithUnlabelledInput());

        var runner = BuildRunner(db, storageDb, auditDb, handler, new BlueprintsOptions());
        await runner.RunCycleAsync(CancellationToken.None);

        using var observer = OpenContext(connectionString);
        var synced = await observer.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == repo.Id);
        synced.LastSyncStatus.Should().Be(BlueprintSyncStatus.Error,
            "the schema-invalid blueprint must have failed the cycle");

        var rejections = await observer.AuditEntries.AsNoTracking()
            .Where(a => a.EventType == RejectedEvent)
            .ToListAsync();

        rejections.Should().ContainSingle(
            "the rejection audit row names WHICH blueprint was refused and why — the repository row only " +
            "carries the last error string, so a row discarded with the runner's rollback leaves no trail");
        rejections[0].MetadataJson.Should().Contain("broken-lights",
            "the surviving row must still identify the rejected blueprint");
    }

    [Fact]
    public async Task Periodic_sync_audits_an_oversized_blueprint_durably()
    {
        const string TestName = nameof(Periodic_sync_audits_an_oversized_blueprint_durably);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(TestName);

        using var db = await TestDbContextFactory.CreateAsync(TestName);
        using var storageDb = OpenContext(connectionString);
        using var auditDb = OpenContext(connectionString);

        var repo = await SeedRepositoryAsync(db);
        var handler = HandlerServing("sha-oversized", "huge-lights", WorkflowContent("Huge Lights"));

        var options = new BlueprintsOptions { MaxManifestSizeBytes = 32 };

        var runner = BuildRunner(db, storageDb, auditDb, handler, options);
        await runner.RunCycleAsync(CancellationToken.None);

        using var observer = OpenContext(connectionString);
        var synced = await observer.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == repo.Id);
        synced.LastSyncStatus.Should().Be(BlueprintSyncStatus.Error,
            "the oversized blueprint must have failed the cycle");

        var rejections = await observer.AuditEntries.AsNoTracking()
            .Where(a => a.EventType == RejectedEvent)
            .ToListAsync();

        rejections.Should().ContainSingle(
            "an oversized blueprint is refused the same way as a schema-invalid one, and its audit row must " +
            "survive the runner's rollback too");
        rejections[0].MetadataJson.Should().Contain("huge-lights",
            "the surviving row must still identify the rejected blueprint");
    }

    [Fact]
    public async Task Manual_sync_audits_a_schema_invalid_blueprint_durably()
    {
        const string TestName = nameof(Manual_sync_audits_a_schema_invalid_blueprint_durably);
        var connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(TestName);

        using var db = await TestDbContextFactory.CreateAsync(TestName);
        using var storageDb = OpenContext(connectionString);
        using var auditDb = OpenContext(connectionString);

        var repo = await SeedRepositoryAsync(db);
        var handler = HandlerServing("sha-bad-schema", "broken-lights", ContentWithUnlabelledInput());

        var service = BuildService(db, auditDb, ProviderOver(storageDb), handler, new BlueprintsOptions());

        var sync = await Record.ExceptionAsync(
            () => service.SyncRepositoryAsync(OwnerUserId, repo.Id, cancellationToken: CancellationToken.None));
        sync.Should().BeOfType<InvalidBlueprintManifestException>(
            "the manual sync surfaces the rejection to the caller rather than swallowing it");

        using var observer = OpenContext(connectionString);
        var rejections = await observer.AuditEntries.AsNoTracking()
            .Where(a => a.EventType == RejectedEvent)
            .ToListAsync();

        rejections.Should().ContainSingle(
            "the manual path runs outside any transaction, so its rejection row must be durable");
        rejections[0].MetadataJson.Should().Contain("broken-lights",
            "the row must identify the rejected blueprint");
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

    private static FakeUpstreamHandler HandlerServing(string sha, string blueprintId, string content) =>
        new()
        {
            CommitSha = sha,
            ManifestJson = ManifestWith(blueprintId, content),
            Files = { [$"{blueprintId}.json"] = content },
        };

    private static string ManifestWith(string blueprintId, string content)
    {
        var entry = new
        {
            id = blueprintId,
            name = blueprintId,
            version = "1.0.0",
            file = $"{blueprintId}.json",
            checksum = ChecksumFor(content),
            tags = Array.Empty<string>(),
            author = "Test",
            description = $"Blueprint {blueprintId}",
        };
        return JsonSerializer.Serialize(new { schemaVersion = 1, blueprints = new[] { entry } });
    }

    private static string ContentWithUnlabelledInput() =>
        JsonSerializer.Serialize(new
        {
            schemaVersion = "1",
            exportedAtUtc = "2026-05-01T00:00:00+00:00",
            name = "Broken Lights",
            description = (string?)null,
            definitionJson = SeededWorkflow.StartOnly,
            inputs = new[] { new { name = "threshold", selector = new { type = "number" } } },
        });

    private static string WorkflowContent(string name) =>
        $$"""{"schemaVersion":"1","exportedAtUtc":"2026-05-01T00:00:00+00:00","name":"{{name}}","description":null,"definitionJson":"{\"nodes\":[{\"configuration\":{},\"position\":{\"x\":0,\"y\":0},\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"}],\"edges\":[]}"}""";

    private static string ChecksumFor(string content) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static ReeveDbContext OpenContext(string connectionString) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options);

    private static IObjectStorageProvider ProviderOver(ReeveDbContext storageDb)
    {
        var encryptor = new ObjectStorageEncryptor(TestDbContextFactory.DataProtectionProvider);
        return TestObjectStorageProviderHelpers.CreateProvider(
            new DatabaseObjectStorageBackend(storageDb, encryptor, BackendCapReader.CreateForTests()));
    }

    private static BlueprintRepositorySyncRunner BuildRunner(
        ReeveDbContext db, ReeveDbContext storageDb, ReeveDbContext auditDb,
        FakeUpstreamHandler handler, BlueprintsOptions options)
    {
        var provider = ProviderOver(storageDb);
        var service = BuildService(db, auditDb, provider, handler, options);

        var serviceProvider = Substitute.For<IServiceProvider>();
        WorkflowContextForTests.ServedBy(serviceProvider, db);
        serviceProvider.GetService(typeof(BlueprintRepositoryService)).Returns(service);
        serviceProvider.GetService(typeof(IObjectStorageProvider)).Returns(provider);

        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(serviceProvider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        var safeMode = Substitute.For<ISafeModeState>();
        safeMode.IsActive.Returns(false);

        return new BlueprintRepositorySyncRunner(
            scopeFactory, safeMode, NullLogger<BlueprintRepositorySyncRunner>.Instance);
    }

    private static BlueprintRepositoryService BuildService(
        ReeveDbContext db, ReeveDbContext auditDb, IObjectStorageProvider provider,
        FakeUpstreamHandler handler, BlueprintsOptions options)
    {
        var clock = new TestClock(new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero));

        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));

        var sharedWriter = new AuditWriter(db, clock, NullLogger<AuditWriter>.Instance);
        var scopedWriter = new AuditWriter(auditDb, clock, NullLogger<AuditWriter>.Instance);

        BlueprintRepositoryService service = null!;
        service = new BlueprintRepositoryService(
            db, db.WorkflowStore(), Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(),
            WorkflowContextForTests.TransactionFor(db),
            workflowService: null!, draftPublisher: null!, compiler: null!, workflowSecrets: null!, sharedWriter, clock,
            httpClientFactory, new BlueprintBindingValidator(Substitute.For<IBlueprintEntityResolver>()),
            Options.Create(options), provider,
            Substitute.For<Reeve.Application.Authorization.IAuthorizationService>(),
            new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())),
            Substitute.For<IRepositoryCredentialStore>(),
            new SsrfGuard(Options.Create(new SsrfGuardOptions()), NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None),
            Substitute.For<IBlockedEgressRecorder>(),
            BlueprintAuditScopeFactory.ServingWriter(scopedWriter, () => service), NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(), NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(), DeploymentCapabilities.All, new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], [], true), syncLocks: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(), marketplaceOptions: Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Configuration.BlueprintMarketplaceOptions()), logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Blueprints.BlueprintRepositoryService>.Instance);
        return service;
    }

    private sealed class FakeUpstreamHandler : HttpMessageHandler
    {
        public string CommitSha { get; set; } = "sha-default";

        public string ManifestJson { get; set; } = "{\"schemaVersion\":1,\"blueprints\":[]}";

        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();

            if (url.Contains("api.github.com", StringComparison.Ordinal) &&
                url.Contains("/commits/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(CommitSha),
                });
            }

            if (url.EndsWith("reeve-blueprints.json", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ManifestJson),
                });
            }

            foreach (var (file, content) in Files)
            {
                if (url.EndsWith(file, StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(content),
                    });
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
