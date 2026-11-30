using AwesomeAssertions;
using Reeve.Infrastructure.Blueprints;
using Xunit;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintRepositoryServiceDefinitionComparisonTests
{
    [Fact]
    public void SameDefinitionJson_IgnoresObjectKeyOrderAndWhitespace()
    {
        const string stored = "{ \"nodes\": [{\"id\":\"one\",\"configuration\":{\"value\":1}}] }";
        const string rendered = "{\"nodes\":[{\"configuration\": { \"value\": 1 }, \"id\": \"one\"}]}";

        BlueprintRepositoryService.SameDefinitionJson(stored, rendered).Should().BeTrue();
    }

    [Fact]
    public void SameDefinitionJson_DetectsAChangedValue()
    {
        const string stored = "{\"nodes\":[{\"id\":\"one\",\"configuration\":{\"value\":1}}]}";
        const string rendered = "{\"nodes\":[{\"id\":\"one\",\"configuration\":{\"value\":2}}]}";

        BlueprintRepositoryService.SameDefinitionJson(stored, rendered).Should().BeFalse();
    }

    [Fact]
    public void SameDefinitionJson_HandlesExponentSpellingLikeJsonb()
    {
        BlueprintRepositoryService.SameDefinitionJson("{\"value\":1e2}", "{\"value\":100}").Should().BeTrue();
        BlueprintRepositoryService.SameDefinitionJson("{\"value\":1}", "{\"value\":1.0}").Should().BeFalse();
    }

    [Fact]
    public void SameDefinitionJson_TreatsDuplicateObjectKeysAsChanged()
    {
        BlueprintRepositoryService.SameDefinitionJson("{\"value\":1,\"value\":2}", "{\"value\":2}").Should().BeFalse();
    }

    [Fact]
    public void SameDefinitionJson_TreatsInvalidJsonAsChanged()
    {
        BlueprintRepositoryService.SameDefinitionJson("{", "{}").Should().BeFalse();
    }
}
