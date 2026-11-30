using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public class RepositoryStrategyTests
{
    private static BlueprintRepository Blueprint(RepositoryStrategy strategy, string? @ref) =>
        new(Guid.NewGuid(), "n", "https://github.com/o/r", "develop", "/", null, true,
            BlueprintTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch, strategy, @ref);

    [Fact]
    public void Branch_strategy_uses_branch_as_effective_ref()
    {
        Blueprint(RepositoryStrategy.Branch, null).EffectiveRef.Should().Be("develop");
    }

    [Fact]
    public void Tag_strategy_uses_ref_as_effective_ref()
    {
        Blueprint(RepositoryStrategy.Tag, "v1.2.3").EffectiveRef.Should().Be("v1.2.3");
    }

    [Fact]
    public void Tag_strategy_without_ref_falls_back_to_branch()
    {
        Blueprint(RepositoryStrategy.Tag, null).EffectiveRef.Should().Be("develop");
    }

    [Fact]
    public void Default_strategy_is_branch()
    {
        var repo = new BlueprintRepository(Guid.NewGuid(), "n", "https://github.com/o/r", "main", "/", null, true,
            BlueprintTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        repo.Strategy.Should().Be(RepositoryStrategy.Branch);
        repo.EffectiveRef.Should().Be("main");
    }

    [Fact]
    public void UpdateSettings_can_switch_to_tag()
    {
        var repo = Blueprint(RepositoryStrategy.Branch, null);
        repo.UpdateSettings(null, null, null, null, null, RepositoryStrategy.Tag, "v2.0.0");
        repo.Strategy.Should().Be(RepositoryStrategy.Tag);
        repo.EffectiveRef.Should().Be("v2.0.0");
    }

    [Fact]
    public void Widget_effective_ref_honours_tag()
    {
        var repo = new WidgetRepository(Guid.NewGuid(), "n", "https://github.com/o/r", "main", "/", null, true,
            WidgetTrustLevel.Community, Guid.NewGuid(), DateTimeOffset.UnixEpoch, RepositoryStrategy.Tag, "v9");
        repo.EffectiveRef.Should().Be("v9");
    }
}
