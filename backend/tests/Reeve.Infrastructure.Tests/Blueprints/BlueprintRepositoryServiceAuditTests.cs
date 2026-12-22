using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Configuration;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Reeve.Infrastructure.Tests.Security;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintRepositoryServiceAuditTests : IDisposable
{
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private readonly IObjectStorageProvider storage = TestObjectStorageHelpers.CreateProvider(new InMemoryObjectStorageBackend());
    private readonly List<AuditEntry> audited = [];
    private readonly CapturingLoggerProvider logs = new();
    private readonly Guid userId = Guid.NewGuid();

    public void Dispose()
    {
        db.Dispose();
        logs.Dispose();
    }

    private BlueprintRepositoryService CreateService()
    {
        var audit = Substitute.For<IAuditWriter>();
        audit.WriteAsync(Arg.Do<AuditEntry>(audited.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        return new(
            db: db, workflowDb: null!, modelRevalidator: null!, workflowTransaction: null!, workflowService: null!,
            draftPublisher: null!, compiler: null!, workflowSecrets: null!, auditWriter: audit,
            clock: clock, httpClientFactory: null!,
            bindingValidator: null!, options: null!, objectStorageProvider: storage, authorizationService: null!,
            hostPolicy: new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())), credentialStore: null!,
            ssrfGuard: TestEgressAllowlistProvider.GuardWith(new TestAllowlist { AllowedHosts = ["github.com"] }),
            blockedEgressRecorder: Substitute.For<IBlockedEgressRecorder>(),
            scopeFactory: null!, changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
            indexesConfig: Substitute.For<IFeatureConfig<IndexesConfig>>(),
            capabilities: DeploymentCapabilities.All, blockRegistry: null!,
            repositorySyncs: Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            marketplaceOptions: Options.Create(new BlueprintMarketplaceOptions()),
            logger: loggerFactory.CreateLogger<BlueprintRepositoryService>());
    }

    private AuditEntry Single(string action) => audited.Should().ContainSingle(a => a.Action == action).Subject;

    [Fact]
    public async Task Adding_editing_and_removing_a_repository_are_audited_with_what_was_changed()
    {
        var added = await CreateService().AddRepositoryAsync(
            userId, new AddBlueprintRepositoryRequest("Lights", "https://github.com/acme/lights", "main", "Verified", RawUrlTemplate: null));
        await CreateService().UpdateRepositoryAsync(
            userId, added.Id, new UpdateBlueprintRepositoryRequest("Lamps", "stable", null, null, false));
        await CreateService().DeleteRepositoryAsync(userId, added.Id);

        audited.Select(a => a.Action).Should().Equal(
            "blueprint_repository.created", "blueprint_repository.updated", "blueprint_repository.deleted");
        audited.Should().AllSatisfy(a =>
        {
            a.ActorUserId.Should().Be(userId);
            a.EntityType.Should().Be("BlueprintRepository");
            a.EntityId.Should().Be(added.Id);
        });
        JsonSerializer.Serialize(Single("blueprint_repository.created").Metadata).Should().Be("""{"Name":"Lights"}""");
        JsonSerializer.Serialize(Single("blueprint_repository.updated").Metadata).Should().Be(
            """{"Name":"Lamps","Url":"https://github.com/acme/lights","Branch":"stable","Enabled":false}""");
        JsonSerializer.Serialize(Single("blueprint_repository.deleted").Metadata).Should().Be(
            $$"""{"Id":"{{added.Id}}","Name":"Lamps","Url":"https://github.com/acme/lights","Branch":"stable"}""");
    }

    [Fact]
    public async Task Uninstalling_is_audited_with_the_installation_it_removed()
    {
        var installation = new BlueprintInstallation(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "lights", "1.2.0", null, DateTimeOffset.UnixEpoch, userId);
        db.BlueprintInstallations.Add(installation);
        await db.SaveChangesAsync();

        await CreateService().UninstallBlueprintAsync(userId, installation.Id);

        var entry = Single("blueprint.uninstalled");
        entry.ActorUserId.Should().Be(userId);
        entry.EntityType.Should().Be("Blueprint");
        entry.EntityId.Should().Be(installation.Id);
        JsonSerializer.Serialize(entry.Metadata).Should().Be(
            $$"""{"BlueprintId":"lights","RepositoryId":"{{installation.RepositoryId}}","InstalledVersion":"1.2.0","WorkflowId":"{{installation.WorkflowId}}"}""");
    }

    [Fact]
    public async Task A_skipped_binding_check_is_logged_as_a_warning_under_the_service_category()
    {
        var entry = new BlueprintCacheEntry(Guid.NewGuid(), Guid.NewGuid(), "broken", "1.0.0", "sha256:x", false, DateTimeOffset.UnixEpoch);
        db.BlueprintCacheEntries.Add(entry);
        var installation = new BlueprintInstallation(
            Guid.NewGuid(), Guid.NewGuid(), entry.RepositoryId, "broken", "1.0.0", null, DateTimeOffset.UnixEpoch, userId);
        db.BlueprintInstallations.Add(installation);
        await db.SaveChangesAsync();
        await storage.ForCore("blueprint-cache").PutBytesAsync(entry.ContentKey, Encoding.UTF8.GetBytes(
            """{"name":"x","definitionJson":"{}","inputs":[{"name":"on","label":"On","default":"yes","selector":{"type":"boolean"}}]}"""),
            options: null);

        await CreateService().ValidateAllInstallationsAsync(userId, Guid.Empty);

        var warning = logs.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
        warning.Category.Should().Be(typeof(BlueprintRepositoryService).FullName);
        warning.Message.Should().Be(
            $"Skipping the binding check of blueprint installation {installation.Id}: its cached content has an invalid input schema.");
    }

    [Fact]
    public async Task A_failed_install_history_prune_is_logged_as_a_warning_and_not_thrown()
    {
        var installation = new BlueprintInstallation(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "lights", "1.0.0", null, DateTimeOffset.UnixEpoch, userId);
        var historyRow = new BlueprintInstall(Guid.NewGuid(), installation.RepositoryId, "lights", "2.0.0", DateTimeOffset.UnixEpoch, userId);
        var disposed = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        await disposed.DisposeAsync();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var writer = new BlueprintInstallHistoryWriter(
            disposed, Substitute.For<ISystemClock>(), storage, Options.Create(new BlueprintMarketplaceOptions()),
            loggerFactory.CreateLogger<BlueprintRepositoryService>());

        await writer.PruneAsync(historyRow, installation);

        var warning = logs.Entries.Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Exception.Should().BeOfType<ObjectDisposedException>();
        warning.Message.Should().Be("Pruning the install history of blueprint lights failed.");
    }

    private sealed record LogEntry(string Category, LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<LogEntry> entries = [];

        public IReadOnlyList<LogEntry> Entries => entries;

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, List<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Add(new LogEntry(category, logLevel, formatter(state, exception), exception));
        }
    }
}
