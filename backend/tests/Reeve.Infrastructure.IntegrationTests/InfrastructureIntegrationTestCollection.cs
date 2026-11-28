namespace Reeve.Infrastructure.IntegrationTests;

[CollectionDefinition("InfrastructureIntegration")]
public class InfrastructureIntegrationTestCollection : ICollectionFixture<PostgresContainerFixture>, ICollectionFixture<RedisContainerFixture>
{
}
