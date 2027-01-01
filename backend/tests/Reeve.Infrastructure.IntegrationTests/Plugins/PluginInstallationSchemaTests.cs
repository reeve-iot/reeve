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
    public async Task A_second_record_for_a_type_is_refused_whatever_its_repository()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_second_record_for_a_type_is_refused_whatever_its_repository));
        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "my-plugin", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), "my-plugin", "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch));

        var act = async () => await db.SaveChangesAsync();

        var postgresException = (await act.Should().ThrowAsync<DbUpdateException>())
            .WithInnerException<PostgresException>().Which;
        postgresException.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
        postgresException.ConstraintName.Should().Be("IX_plugin_installations_PluginTypeId");
    }
}
