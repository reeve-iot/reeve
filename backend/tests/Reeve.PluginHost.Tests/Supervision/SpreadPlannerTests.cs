using AwesomeAssertions;
using Reeve.PluginHost.Supervision;
using Xunit;

namespace Reeve.PluginHost.Tests.Supervision;

public sealed class SpreadPlannerTests
{
    private static readonly IComparer<string> Order = StringComparer.Ordinal;

    [Fact]
    public void Uneven_silos_end_up_differing_by_at_most_one_with_the_fewest_moves()
    {
        var activations = On("a", 1, 2, 3, 4, 5).Concat(On("b", 6, 7)).ToList();

        var moves = SpreadPlanner.Plan(["a", "b", "c"], activations, Order);

        moves.Should().HaveCount(2);
        moves.Should().OnlyContain(move => move.From == "a" && move.To == "c");
        CountsAfter(["a", "b", "c"], activations, moves).Should().Equal(3, 2, 2);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(2, 3)]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    public void Silos_that_are_already_even_are_left_alone(int first, int second)
    {
        var activations = On("a", [.. Enumerable.Range(1, first)]).Concat(On("b", [.. Enumerable.Range(10, second)])).ToList();

        SpreadPlanner.Plan(["a", "b"], activations, Order).Should().BeEmpty();
    }

    [Fact]
    public void More_silos_than_instances_give_each_instance_its_own_silo()
    {
        var activations = On("a", 1, 2).ToList();

        var moves = SpreadPlanner.Plan(["a", "b", "c", "d"], activations, Order);

        moves.Should().ContainSingle();
        CountsAfter(["a", "b", "c", "d"], activations, moves).Should().Equal(1, 1, 0, 0);
    }

    [Fact]
    public void An_empty_new_silo_takes_its_share()
    {
        var activations = On("a", 1, 2, 3).Concat(On("b", 4, 5, 6)).ToList();

        var moves = SpreadPlanner.Plan(["a", "b", "c"], activations, Order);

        moves.Should().HaveCount(2);
        moves.Should().OnlyContain(move => move.To == "c");
        CountsAfter(["a", "b", "c"], activations, moves).Should().Equal(2, 2, 2);
    }

    [Fact]
    public void The_order_of_the_input_does_not_change_the_moves()
    {
        var activations = On("a", 1, 2, 3, 4, 5, 6, 7).Concat(On("b", 8)).ToList();

        var moves = SpreadPlanner.Plan(["a", "b", "c"], activations, Order);

        SpreadPlanner.Plan(["c", "b", "a"], Enumerable.Reverse(activations), Order).Should().Equal(moves);
    }

    [Fact]
    public void An_instance_on_a_silo_that_takes_no_instances_is_not_planned()
    {
        var activations = On("a", 1, 2).Concat(On("leaving", 3, 4, 5, 6)).ToList();

        var moves = SpreadPlanner.Plan(["a", "b"], activations, Order);

        new[] { Id(1), Id(2) }.Should().Contain(moves.Should().ContainSingle().Which.InstanceId);
    }

    [Fact]
    public void An_instance_listed_on_two_silos_counts_once_on_the_emptier_one()
    {
        var activations = On("a", 1, 2, 3, 4).Concat(On("b", 3, 4)).ToList();

        SpreadPlanner.Plan(["a", "b"], activations, Order).Should().BeEmpty();
    }

    private static Guid Id(int number) => new(number, 0, 0, new byte[8]);

    private static IEnumerable<(Guid InstanceId, string Silo)> On(string silo, params int[] numbers) =>
        numbers.Select(number => (Id(number), silo));

    private static List<int> CountsAfter(string[] silos, IReadOnlyList<(Guid InstanceId, string Silo)> activations, IReadOnlyList<SpreadMove<string>> moves)
    {
        var placed = activations.ToDictionary(activation => activation.InstanceId, activation => activation.Silo);
        foreach (var move in moves)
        {
            placed[move.InstanceId].Should().Be(move.From);
            placed[move.InstanceId] = move.To;
        }

        return [.. silos.Select(silo => placed.Values.Count(held => held == silo))];
    }
}
