using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Observability;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Repositories;

public class RepositoryCredentialStoreTests : IDisposable
{
    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private readonly ReeveDbContext db;
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly RepositoryCredentialStore store;

    public RepositoryCredentialStoreTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        db = new ReeveDbContext(options);
        store = CreateStore(new PluginsOptions());
    }

    private RepositoryCredentialStore CreateStore(PluginsOptions pluginsOptions, Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>? indexes = null, KnownSecretRegistry? secrets = null, IDataProtectionProvider? protection = null, Reeve.Application.Configuration.IDeploymentCapabilities? capabilities = null)
    {
        var monitor = Substitute.For<IOptionsMonitor<PluginsOptions>>();
        monitor.CurrentValue.Returns(pluginsOptions);
        return new RepositoryCredentialStore(
            db, new FixedClock(DateTimeOffset.UnixEpoch), auditWriter,
            protection ?? new EphemeralDataProtectionProvider(), monitor, secrets ?? new KnownSecretRegistry(),
            indexes ?? NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            capabilities ?? Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task A_declared_indexs_credential_resolves_to_its_in_memory_token_and_registers_it_for_redaction()
    {
        var secrets = new KnownSecretRegistry();
        var declared = new DeclaredIndexes(DeclaredIndexes.Index("acme", "test-pat-declared-token-0123456789"));
        var managedStore = CreateStore(new PluginsOptions(), declared, secrets);
        var credentialId = declared.TryGet()!.Indexes.Single().CredentialId!.Value;

        var token = await managedStore.GetTokenAsync(credentialId);

        token.Should().Be("test-pat-declared-token-0123456789");
        secrets.Mask("log test-pat-declared-token-0123456789").Should().NotContain("test-pat-declared-token-0123456789");
    }

    [Fact]
    public async Task A_credential_no_declared_index_owns_is_not_answered_from_the_declared_tokens()
    {
        var declared = new DeclaredIndexes(DeclaredIndexes.Index("acme", "test-pat-declared-token-0123456789"));

        var token = await CreateStore(new PluginsOptions(), declared).GetTokenAsync(Guid.NewGuid());

        token.Should().BeNull();
    }

    [Fact]
    public async Task A_declared_official_index_without_a_token_still_resolves_the_official_token()
    {
        var declared = new DeclaredIndexes(DeclaredIndexes.Index("official", credentialId: SeedIds.OfficialIndexCredentialId));
        var managedStore = CreateStore(new PluginsOptions { OfficialIndexToken = "test-pat-official-index-123" }, declared);

        (await managedStore.GetTokenAsync(SeedIds.OfficialIndexCredentialId)).Should().Be("test-pat-official-index-123");
    }

    [Fact]
    public async Task GetTokenAsync_returns_env_token_for_the_official_index_sentinel()
    {
        var sentinelStore = CreateStore(new PluginsOptions { OfficialIndexToken = "test-pat-official-index-123" });

        var token = await sentinelStore.GetTokenAsync(SeedIds.OfficialIndexCredentialId);

        token.Should().Be("test-pat-official-index-123", "the sentinel resolves to the env-provided token, not the DB");
    }

    [Fact]
    public async Task GetTokenAsync_returns_null_for_the_sentinel_when_env_token_unset()
    {
        var token = await store.GetTokenAsync(SeedIds.OfficialIndexCredentialId);

        token.Should().BeNull();
    }

    [Fact]
    public async Task GetTokenAsync_treats_blank_env_token_for_the_sentinel_as_null()
    {
        var sentinelStore = CreateStore(new PluginsOptions { OfficialIndexToken = "   " });

        var token = await sentinelStore.GetTokenAsync(SeedIds.OfficialIndexCredentialId);

        token.Should().BeNull("a whitespace-only token is treated as unset");
    }

    [Fact]
    public async Task GetTokenAsync_never_returns_the_env_token_for_a_non_sentinel_id()
    {
        var sentinelStore = CreateStore(new PluginsOptions { OfficialIndexToken = "test-pat-official-index-123" });

        var token = await sentinelStore.GetTokenAsync(Guid.NewGuid());

        token.Should().BeNull("only the sentinel id resolves to the env token; a random id must not leak it");
    }

    [Fact]
    public async Task GetTokenAsync_returns_a_real_credentials_db_token_even_when_the_env_token_is_set()
    {
        var sentinelStore = CreateStore(new PluginsOptions { OfficialIndexToken = "test-pat-official-index-123" });
        var dto = await sentinelStore.CreateAsync(Guid.NewGuid(), "gitlab.com", "real", "test-pat-real-token");

        var token = await sentinelStore.GetTokenAsync(dto.Id);

        token.Should().Be("test-pat-real-token");
    }

    [Fact]
    public async Task Create_then_GetToken_round_trips_plaintext()
    {
        var dto = await store.CreateAsync(Guid.NewGuid(), "GitLab.com", "Acme token", "test-pat-secret-123");

        dto.Host.Should().Be("gitlab.com", "host is normalised to lower-case");
        dto.Label.Should().Be("Acme token");

        var token = await store.GetTokenAsync(dto.Id);
        token.Should().Be("test-pat-secret-123");
    }

    [Fact]
    public async Task Stored_token_is_encrypted_at_rest()
    {
        var dto = await store.CreateAsync(Guid.NewGuid(), "gitlab.com", "t", "plaintext-token");

        var row = await db.RepositoryCredentials.AsNoTracking().SingleAsync(c => c.Id == dto.Id);
        row.EncryptedToken.Should().NotContain("plaintext-token");
    }

    [Fact]
    public async Task List_returns_metadata_without_tokens()
    {
        await store.CreateAsync(Guid.NewGuid(), "gitlab.com", "a", "tok-a");
        await store.CreateAsync(Guid.NewGuid(), "github.com", "b", "tok-b");

        var list = await store.ListAsync();
        list.Should().HaveCount(2);
        list.Should().Contain(c => c.Host == "gitlab.com" && c.Label == "a");
    }

    [Fact]
    public async Task Delete_removes_credential()
    {
        var dto = await store.CreateAsync(Guid.NewGuid(), "gitlab.com", "a", "tok");
        await store.DeleteAsync(Guid.NewGuid(), dto.Id);

        (await store.GetTokenAsync(dto.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Delete_missing_throws()
    {
        var act = () => store.DeleteAsync(Guid.NewGuid(), Guid.NewGuid());
        await act.Should().ThrowAsync<RepositoryCredentialNotFoundException>();
    }

    [Fact]
    public async Task Delete_detaches_credential_from_referencing_repositories_and_indexes()
    {
        var userId = Guid.NewGuid();
        var dto = await store.CreateAsync(userId, "gitlab.com", "shared", "tok");

        var widget = new WidgetRepository(
            Guid.NewGuid(), "w", "https://gitlab.com/a/w", "main", "/", null,
            true, WidgetTrustLevel.Community, userId, DateTimeOffset.UnixEpoch, credentialId: dto.Id);
        var blueprint = new BlueprintRepository(
            Guid.NewGuid(), "b", "https://gitlab.com/a/b", "main", "/", null,
            true, BlueprintTrustLevel.Community, userId, DateTimeOffset.UnixEpoch, credentialId: dto.Id);
        var index = new ResourceIndex(
            Guid.NewGuid(), "idx", "https://gitlab.com/a/i/raw/master/index.json", "master",
            0, dto.Id, userId, DateTimeOffset.UnixEpoch);
        db.WidgetRepositories.Add(widget);
        db.BlueprintRepositories.Add(blueprint);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();

        await store.DeleteAsync(userId, dto.Id);

        (await db.WidgetRepositories.AsNoTracking().SingleAsync(r => r.Id == widget.Id)).CredentialId.Should().BeNull();
        (await db.BlueprintRepositories.AsNoTracking().SingleAsync(r => r.Id == blueprint.Id)).CredentialId.Should().BeNull();
        (await db.ResourceIndexes.AsNoTracking().SingleAsync(i => i.Id == index.Id)).CredentialId.Should().BeNull();
    }

    [Fact]
    public async Task Create_writes_an_audit_entry_referencing_the_credential_id_without_the_token()
    {
        var userId = Guid.NewGuid();

        var dto = await store.CreateAsync(userId, "gitlab.com", "Acme token", "test-pat-secret-123");

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e =>
                e.Action == "repository_credential.created" &&
                e.EntityType == "RepositoryCredential" &&
                e.EntityId == dto.Id &&
                e.ActorUserId == userId &&
                !System.Text.Json.JsonSerializer.Serialize(e.Metadata).Contains("test-pat-secret-123")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_writes_an_audit_entry_referencing_the_credential_id()
    {
        var userId = Guid.NewGuid();
        var dto = await store.CreateAsync(userId, "gitlab.com", "a", "tok");
        auditWriter.ClearReceivedCalls();

        await store.DeleteAsync(userId, dto.Id);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e =>
                e.Action == "repository_credential.deleted" &&
                e.EntityType == "RepositoryCredential" &&
                e.EntityId == dto.Id &&
                e.ActorUserId == userId),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_token_is_refused_and_nothing_is_stored(string token)
    {
        var create = () => store.CreateAsync(Guid.NewGuid(), "gitlab.com", "blank", token);

        await create.Should().ThrowAsync<ArgumentException>();
        (await db.RepositoryCredentials.AsNoTracking().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_created_token_is_registered_for_redaction()
    {
        var secrets = new KnownSecretRegistry();
        var secretStore = CreateStore(new PluginsOptions(), secrets: secrets);

        await secretStore.CreateAsync(Guid.NewGuid(), "gitlab.com", "t", "test-pat-created-token-0123456789");

        secrets.Mask("log test-pat-created-token-0123456789").Should().NotContain("test-pat-created-token-0123456789");
    }

    [Fact]
    public async Task Credentials_are_listed_by_host_then_label()
    {
        var user = Guid.NewGuid();
        await store.CreateAsync(user, "gitlab.com", "zeta", "tok-1");
        await store.CreateAsync(user, "github.com", "beta", "tok-2");
        await store.CreateAsync(user, "gitlab.com", "alpha", "tok-3");
        await store.CreateAsync(user, "github.com", "alpha", "tok-4");

        var list = await store.ListAsync();

        list.Select(c => (c.Host, c.Label)).Should().Equal(("github.com", "alpha"), ("github.com", "beta"), ("gitlab.com", "alpha"), ("gitlab.com", "zeta"));
    }

    [Fact]
    public async Task Delete_detaches_credential_from_the_plugin_repositories_that_use_it()
    {
        var userId = Guid.NewGuid();
        var dto = await store.CreateAsync(userId, "gitlab.com", "shared", "tok");
        var plugin = new PluginRepository(Guid.NewGuid(), "registry.example.org/reeve/p", "Plugin", null, true,
            PluginRepositoryProvider.Oci, userId, DateTimeOffset.UnixEpoch, dto.Id);
        db.PluginRepositories.Add(plugin);
        await db.SaveChangesAsync();

        await store.DeleteAsync(userId, dto.Id);

        (await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == plugin.Id)).CredentialId.Should().BeNull();
    }

    [Fact]
    public async Task The_official_index_token_is_registered_for_redaction_when_it_is_set()
    {
        var secrets = new KnownSecretRegistry();
        var officialStore = CreateStore(new PluginsOptions { OfficialIndexToken = "test-pat-official-index-0123456789" }, secrets: secrets);

        await officialStore.GetTokenAsync(SeedIds.OfficialIndexCredentialId);

        secrets.Mask("log test-pat-official-index-0123456789").Should().NotContain("test-pat-official-index-0123456789");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("         ")]
    public async Task A_blank_official_index_token_is_neither_returned_nor_registered_for_redaction(string? token)
    {
        var secrets = new KnownSecretRegistry();
        var officialStore = CreateStore(new PluginsOptions { OfficialIndexToken = token }, secrets: secrets);

        (await officialStore.GetTokenAsync(SeedIds.OfficialIndexCredentialId)).Should().BeNull();

        secrets.Mask("a         b").Should().Be("a         b");
    }

    [Fact]
    public async Task A_stored_token_read_back_is_registered_for_redaction_by_a_store_that_did_not_create_it()
    {
        var protection = new EphemeralDataProtectionProvider();
        var dto = await CreateStore(new PluginsOptions(), protection: protection).CreateAsync(Guid.NewGuid(), "gitlab.com", "t", "test-pat-stored-token-0123456789");
        var secrets = new KnownSecretRegistry();
        var reader = CreateStore(new PluginsOptions(), secrets: secrets, protection: protection);

        var token = await reader.GetTokenAsync(dto.Id);

        token.Should().Be("test-pat-stored-token-0123456789");
        secrets.Mask("log test-pat-stored-token-0123456789").Should().NotContain("test-pat-stored-token-0123456789");
    }

    [Fact]
    public async Task Creating_a_credential_is_refused_while_custom_repositories_is_off_and_stores_nothing()
    {
        var off = CreateStore(new PluginsOptions(), capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.CustomRepositories));

        var act = () => off.CreateAsync(Guid.NewGuid(), "gitlab.com", "a", "tok");

        (await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>())
            .Which.Capability.Should().Be(Reeve.Application.Configuration.CapabilitySwitches.CustomRepositories.Capability);
        (await db.RepositoryCredentials.CountAsync()).Should().Be(0);
        await auditWriter.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task Deleting_a_credential_is_refused_while_custom_repositories_is_off_and_keeps_the_row()
    {
        var dto = await store.CreateAsync(Guid.NewGuid(), "gitlab.com", "a", "tok");
        var off = CreateStore(new PluginsOptions(), capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.CustomRepositories));

        var act = () => off.DeleteAsync(Guid.NewGuid(), dto.Id);

        await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>();
        (await db.RepositoryCredentials.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Listing_and_reading_a_token_stay_open_while_custom_repositories_is_off()
    {
        var protection = new EphemeralDataProtectionProvider();
        var dto = await CreateStore(new PluginsOptions(), protection: protection).CreateAsync(Guid.NewGuid(), "gitlab.com", "a", "tok");
        var off = CreateStore(new PluginsOptions(), protection: protection, capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.CustomRepositories));

        (await off.ListAsync()).Should().ContainSingle().Which.Id.Should().Be(dto.Id);
        (await off.GetTokenAsync(dto.Id)).Should().Be("tok");
    }
}
