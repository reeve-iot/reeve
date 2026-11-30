using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class PersistenceModelTests
{
    [Fact]
    public void Model_places_entities_in_expected_schemas()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Model_places_entities_in_expected_schemas));
        var model = dbContext.Model;

        model.FindEntityType(typeof(User))!.GetSchema().Should().Be("auth");
        model.FindEntityType(typeof(LogicalDevice))!.GetSchema().Should().Be("core");
        model.FindEntityType(typeof(TelemetrySample))!.GetSchema().Should().Be("telemetry");
        model.FindEntityType(typeof(IntegrationStatus))!.GetSchema().Should().Be("integration");
    }

    [Fact]
    public void Model_configures_expected_unique_indexes()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Model_configures_expected_unique_indexes));
        var refreshTokenIndexes = dbContext.Model.FindEntityType(typeof(RefreshToken))!.GetIndexes().ToArray();
        var userIndexes = dbContext.Model.FindEntityType(typeof(User))!.GetIndexes().ToArray();
        var refreshTokenIndexExists = refreshTokenIndexes.Any(index => index.IsUnique && index.Properties.Select(property => property.Name).SequenceEqual(new[] { nameof(RefreshToken.TokenHash) }));
        var normalizedUserNameIndexExists = userIndexes.Any(index => index.IsUnique && index.Properties.Select(property => property.Name).SequenceEqual(new[] { nameof(User.NormalizedUserName) }));

        refreshTokenIndexExists.Should().BeTrue();
        normalizedUserNameIndexExists.Should().BeTrue();
    }

    [Fact]
    public void Model_configures_expected_relationships()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(Model_configures_expected_relationships));
        var currentStateForeignKey = dbContext.Model.FindEntityType(typeof(DeviceCurrentState))!.GetForeignKeys().Single();
        var commandLogForeignKeys = dbContext.Model.FindEntityType(typeof(DeviceCommandLog))!.GetForeignKeys().ToArray();

        currentStateForeignKey.PrincipalEntityType.ClrType.Should().Be(typeof(DeviceSource));
        currentStateForeignKey.IsUnique.Should().BeTrue();

        commandLogForeignKeys.Select(fk => fk.PrincipalEntityType.ClrType)
            .Should().BeEquivalentTo(new[] { typeof(LogicalDevice), typeof(DeviceSource) });

        var sourceForeignKey = commandLogForeignKeys.Single(fk => fk.PrincipalEntityType.ClrType == typeof(DeviceSource));
        sourceForeignKey.DeleteBehavior.Should().Be(DeleteBehavior.SetNull);
    }

    [Fact]
    public void DeviceCurrentState_is_keyed_by_device_source_id()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(DeviceCurrentState_is_keyed_by_device_source_id));
        var entityType = dbContext.Model.FindEntityType(typeof(DeviceCurrentState))!;

        var primaryKey = entityType.FindPrimaryKey()!;
        primaryKey.Properties.Select(p => p.Name).Should().ContainSingle().Which.Should().Be(nameof(DeviceCurrentState.DeviceSourceId));
    }
}
