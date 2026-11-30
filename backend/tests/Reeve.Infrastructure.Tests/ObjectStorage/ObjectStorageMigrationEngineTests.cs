using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Tests.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class ObjectStorageMigrationEngineTests
{
    [Fact]
    public void Snapshotting_is_non_terminal()
    {
        ObjectStorageMigrationStatus.IsTerminal(ObjectStorageMigrationStatus.Snapshotting).Should().BeFalse();
        ObjectStorageMigrationStatus.IsNonTerminal(ObjectStorageMigrationStatus.Snapshotting).Should().BeTrue();
    }

    [Theory]
    [InlineData("snapshotting")]
    [InlineData("copying")]
    [InlineData("verifying")]
    [InlineData("cutover")]
    [InlineData("pending")]
    [InlineData("some-future-state")]
    [InlineData("resnapshotting")]
    [InlineData("")]
    [InlineData("DONE")]
    public void Unknown_and_live_status_values_are_treated_as_non_terminal(string status)
    {
        ObjectStorageMigrationStatus.IsTerminal(status).Should().BeFalse();
        ObjectStorageMigrationStatus.IsNonTerminal(status).Should().BeTrue();
    }

    [Theory]
    [InlineData("done")]
    [InlineData("failed")]
    public void Only_done_and_failed_are_terminal(string status)
    {
        ObjectStorageMigrationStatus.IsTerminal(status).Should().BeTrue();
        ObjectStorageMigrationStatus.IsNonTerminal(status).Should().BeFalse();
    }

    [Fact]
    public void Write_lock_reports_active_migration_for_a_snapshotting_row()
    {
        var cache = TestObjectStorageHelpers.CreateInactiveCache();
        cache.IsMigrationActive.Should().BeFalse();

        cache.UpdateMigrationStatus(Guid.NewGuid(), ObjectStorageMigrationStatus.Snapshotting);

        cache.IsMigrationActive.Should().BeTrue();
        cache.CurrentMigrationStatus.Should().Be(ObjectStorageMigrationStatus.Snapshotting);
    }

    [Fact]
    public void Write_lock_reports_active_migration_for_an_unknown_status_row()
    {
        var cache = TestObjectStorageHelpers.CreateInactiveCache();

        cache.UpdateMigrationStatus(Guid.NewGuid(), "unrecognised-status");

        cache.IsMigrationActive.Should().BeTrue();
    }

    [Fact]
    public void Write_lock_clears_only_on_a_terminal_row()
    {
        var cache = TestObjectStorageHelpers.CreateInactiveCache();

        cache.UpdateMigrationStatus(Guid.NewGuid(), ObjectStorageMigrationStatus.Snapshotting);
        cache.IsMigrationActive.Should().BeTrue();

        cache.UpdateMigrationStatus(Guid.NewGuid(), ObjectStorageMigrationStatus.Done);
        cache.IsMigrationActive.Should().BeFalse();
    }
}
