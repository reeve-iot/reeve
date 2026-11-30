using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class MigrationStatusCacheTests
{
    private static MigrationStatusCache CreateCache()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        return new MigrationStatusCache(services.GetRequiredService<IServiceScopeFactory>());
    }

    [Fact]
    public void Default_state_has_db_backend_and_no_active_migration()
    {
        var cache = CreateCache();

        cache.ActiveBackend.Should().Be("db");
        cache.IsMigrationActive.Should().BeFalse();
        cache.CurrentMigrationId.Should().BeNull();
        cache.CurrentMigrationStatus.Should().BeNull();
    }

    [Theory]
    [InlineData(ObjectStorageMigrationStatus.Pending, true)]
    [InlineData(ObjectStorageMigrationStatus.Copying, true)]
    [InlineData(ObjectStorageMigrationStatus.Verifying, true)]
    [InlineData(ObjectStorageMigrationStatus.Cutover, true)]
    [InlineData(ObjectStorageMigrationStatus.Done, false)]
    [InlineData(ObjectStorageMigrationStatus.Failed, false)]
    public void UpdateMigrationStatus_sets_IsMigrationActive_based_on_terminality(string status, bool expectedActive)
    {
        var cache = CreateCache();

        var id = Guid.NewGuid();
        cache.UpdateMigrationStatus(id, status);

        cache.IsMigrationActive.Should().Be(expectedActive);
        cache.CurrentMigrationId.Should().Be(id);
        cache.CurrentMigrationStatus.Should().Be(status);
    }

    [Fact]
    public void UpdateMigrationStatus_with_active_backend_override_updates_both()
    {
        var cache = CreateCache();
        var id = Guid.NewGuid();

        cache.UpdateMigrationStatus(id, ObjectStorageMigrationStatus.Done, "fs");

        cache.ActiveBackend.Should().Be("fs");
        cache.CurrentMigrationStatus.Should().Be(ObjectStorageMigrationStatus.Done);
        cache.IsMigrationActive.Should().BeFalse();
    }

    [Fact]
    public void UpdateActiveBackend_changes_only_backend()
    {
        var cache = CreateCache();
        var id = Guid.NewGuid();
        cache.UpdateMigrationStatus(id, ObjectStorageMigrationStatus.Cutover);

        cache.UpdateActiveBackend("s3");

        cache.ActiveBackend.Should().Be("s3");
        cache.CurrentMigrationId.Should().Be(id);
        cache.CurrentMigrationStatus.Should().Be(ObjectStorageMigrationStatus.Cutover);
        cache.IsMigrationActive.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void UpdateActiveBackend_rejects_null_or_empty(string? badName)
    {
        var cache = CreateCache();
        var act = () => cache.UpdateActiveBackend(badName!);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Observe_drops_config_readers_when_the_active_backend_or_the_migration_changes()
    {
        var cache = CreateCache();
        var drops = 0;
        var migration = Guid.NewGuid();

        cache.Observe(new ObjectStorageAuthorityState("db", null, null), () => drops++);
        cache.Observe(new ObjectStorageAuthorityState("db", migration, ObjectStorageMigrationStatus.Pending), () => drops++);
        cache.Observe(new ObjectStorageAuthorityState("fs", migration, ObjectStorageMigrationStatus.Done), () => drops++);

        drops.Should().Be(3);
        cache.ActiveBackend.Should().Be("fs");
        cache.IsMigrationActive.Should().BeFalse();
    }

    [Fact]
    public void Observe_keeps_config_readers_while_the_same_migration_only_advances()
    {
        var cache = CreateCache();
        var drops = 0;
        var migration = Guid.NewGuid();
        cache.Observe(new ObjectStorageAuthorityState("db", migration, ObjectStorageMigrationStatus.Pending), () => { });

        cache.Observe(new ObjectStorageAuthorityState("db", migration, ObjectStorageMigrationStatus.Copying), () => drops++);
        cache.Observe(new ObjectStorageAuthorityState("db", migration, ObjectStorageMigrationStatus.Copying), () => drops++);

        drops.Should().Be(0);
        cache.IsMigrationActive.Should().BeTrue();
    }

    [Fact]
    public void Engine_updates_do_not_hide_a_change_from_the_next_observation()
    {
        var cache = CreateCache();
        var drops = 0;
        var migration = Guid.NewGuid();
        cache.Observe(new ObjectStorageAuthorityState("db", migration, ObjectStorageMigrationStatus.Cutover), () => { });

        cache.UpdateMigrationStatus(migration, ObjectStorageMigrationStatus.Done, activeBackend: "fs");
        cache.Observe(new ObjectStorageAuthorityState("fs", migration, ObjectStorageMigrationStatus.Done), () => drops++);

        drops.Should().Be(1);
    }
}
