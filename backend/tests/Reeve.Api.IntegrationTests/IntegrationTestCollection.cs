using Xunit;

namespace Reeve.Api.IntegrationTests;

[CollectionDefinition("IntegrationTests")]
public class IntegrationTestCollection : ICollectionFixture<ReeveApiFactory>
{
}
