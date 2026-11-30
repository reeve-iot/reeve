using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using Reeve.Application.Generations;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Cluster.Generations;

public sealed class GenerationServiceCollectionExtensionsTests
{
    private sealed class State { }

    [Fact]
    public void Registers_runner_and_view_for_its_state_type()
    {
        var generation = Substitute.For<IGeneration>();
        var state = new State();
        generation.Get("configured-items").Returns(state);
        var generations = Substitute.For<IClusterGenerations>();
        generations.TryPin().Returns(generation);
        var services = new ServiceCollection();
        services.AddSingleton(generations);
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns(Substitute.For<IClusterScope>());
        services.AddSingleton(scopes);
        services.AddGenerationReaders().AddConfigView<State>("configured-items");
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IConfigView<State>>().TryGet().Should().BeSameAs(state);
        provider.GetRequiredService<IConfigActionRunner>().Should().NotBeNull();
    }
}
