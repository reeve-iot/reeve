using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstallationSchemaTests
{
    [Fact]
    public async Task A_second_record_for_the_same_identity_is_refused()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_second_record_for_the_same_identity_is_refused));
        var repositoryId = Guid.NewGuid();
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "my-plugin", "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));

        var act = async () => await db.SaveChangesAsync();

        var postgresException = (await act.Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>().Which;
        postgresException.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        postgresException.ConstraintName.Should().Be("IX_plugin_installations_RepositoryId_PluginTypeId");
    }

    [Fact]
    public async Task The_same_type_installed_from_two_repositories_is_two_records()
    {
        await using var db = TestDbContextFactory.Create(nameof(The_same_type_installed_from_two_repositories_is_two_records));
        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "my-plugin", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "my-plugin", "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));

        await db.SaveChangesAsync();

        (await db.PluginInstallations.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Two_records_for_one_repository_differing_only_in_case_are_refused()
    {
        await using var db = TestDbContextFactory.Create(nameof(Two_records_for_one_repository_differing_only_in_case_are_refused));
        var repositoryId = Guid.NewGuid();
        db.PluginInstallations.Add(new PluginInstallation(
            repositoryId, "my-plugin", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var otherCase = new PluginInstallation(repositoryId, "my-plugin", "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        db.PluginInstallations.Add(otherCase);
        db.Entry(otherCase).Property(row => row.PluginTypeId).CurrentValue = "My-Plugin";

        var act = async () => await db.SaveChangesAsync();

        var postgresException = (await act.Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>().Which;
        postgresException.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        postgresException.ConstraintName.Should().Be("IX_plugin_installations_RepositoryId_PluginTypeId");
    }

    [Fact]
    public async Task A_staged_verdict_round_trips_through_the_real_schema()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_staged_verdict_round_trips_through_the_real_schema));
        var installation = new PluginInstallation(
            Guid.NewGuid(), "my-plugin", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        installation.StageSignature("1.1.0", SignatureStatus.Verified, "key-b");
        db.PluginInstallations.Add(installation);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.PluginInstallations.SingleAsync();
        stored.StagedSignatureVersion.Should().Be("1.1.0");
        stored.StagedSignatureStatus.Should().Be(SignatureStatus.Verified);
        stored.StagedVerifyingPublicKeyMlDsa65.Should().Be("key-b");
        stored.SignatureStatus.Should().Be(SignatureStatus.Unknown, "staging says nothing about 1.0.0");
    }

    [Fact]
    public async Task A_record_with_nothing_staged_reads_back_empty()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_record_with_nothing_staged_reads_back_empty));
        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "my-plugin", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var stored = await db.PluginInstallations.SingleAsync();
        stored.StagedSignatureVersion.Should().BeNull();
        stored.StagedSignatureStatus.Should().Be(SignatureStatus.Unknown);
        stored.StagedVerifyingPublicKeyMlDsa65.Should().BeNull();
    }
}
