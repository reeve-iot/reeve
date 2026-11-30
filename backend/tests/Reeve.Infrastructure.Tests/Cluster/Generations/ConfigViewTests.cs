using AwesomeAssertions;
using NSubstitute;
using Xunit;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Tests.Cluster.Generations;

public sealed class ConfigViewTests
{
    private sealed class State { }

    [Fact]
    public void Reads_the_state_from_the_generation_returned_by_pin()
    {
        var generation = Substitute.For<IGeneration>();
        var state = new State();
        generation.Get("items").Returns(state);
        var generations = Substitute.For<IClusterGenerations>();
        generations.TryPin().Returns(generation);
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns(Substitute.For<IClusterScope>());
        new ConfigView<State>(scopes, generations, "items").TryGet().Should().BeSameAs(state);
    }

    [Fact]
    public void Answers_null_when_the_replica_does_not_serve()
    {
        var generations = Substitute.For<IClusterGenerations>();
        generations.TryPin().Returns((IGeneration?)null);
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns(Substitute.For<IClusterScope>());
        new ConfigView<State>(scopes, generations, "items").TryGet().Should().BeNull();
    }

    [Fact]
    public void Lets_a_refused_pin_exception_through()
    {
        var generations = Substitute.For<IClusterGenerations>();
        generations.TryPin().Returns(_ => throw new InvalidOperationException());
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns(Substitute.For<IClusterScope>());
        new ConfigView<State>(scopes, generations, "items").Invoking(view => view.TryGet()).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Outside_every_scope_a_read_pins_in_a_unit_of_work_of_its_own_and_ends_it()
    {
        var scope = Substitute.For<IClusterScopeHandle>();
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns((IClusterScope?)null);
        scopes.BeginUnitOfWork().Returns(scope);
        var generation = Substitute.For<IGeneration>();
        var state = new State();
        generation.Get("items").Returns(state);
        var generations = Substitute.For<IClusterGenerations>();
        generations.TryPin().Returns(generation);

        new ConfigView<State>(scopes, generations, "items").TryGet().Should().BeSameAs(state);

        scopes.Received(1).BeginUnitOfWork();
        scope.Received(1).Dispose();
    }

    [Fact]
    public void Outside_every_scope_a_read_answers_null_when_the_replica_does_not_serve()
    {
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns((IClusterScope?)null);
        scopes.BeginUnitOfWork().Returns(Substitute.For<IClusterScopeHandle>());
        var generations = Substitute.For<IClusterGenerations>();
        generations.TryPin().Returns((IGeneration?)null);

        new ConfigView<State>(scopes, generations, "items").TryGet().Should().BeNull();
    }

    [Fact]
    public void Inside_a_scope_a_read_begins_no_scope_of_its_own()
    {
        var scopes = Substitute.For<IClusterScopeAccessor>();
        scopes.Current.Returns(Substitute.For<IClusterScope>());
        var generations = Substitute.For<IClusterGenerations>();
        generations.TryPin().Returns(Substitute.For<IGeneration>());

        new ConfigView<State>(scopes, generations, "items").TryGet();

        scopes.DidNotReceive().BeginUnitOfWork();
    }
}
