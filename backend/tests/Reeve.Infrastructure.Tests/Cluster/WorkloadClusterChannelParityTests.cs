using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class WorkloadClusterChannelParityTests
{
    private const string Prefix = "Workload";

    private static IReadOnlyDictionary<string, string> Constants(Type type, Func<string, bool> take)
        => type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && take(f.Name))
            .ToDictionary(f => f.Name, f => (string)f.GetRawConstantValue()!);

    [Fact]
    public void Every_workload_channel_on_both_sides_carries_the_same_wire_name()
    {
        var reeve = Constants(typeof(ClusterChannels), n => n.StartsWith(Prefix, StringComparison.Ordinal));
        var library = Constants(typeof(WorkloadClusterChannels), _ => true);

        reeve.Should().NotBeEmpty();
        library.Keys.Select(n => Prefix + n).Should().BeEquivalentTo(reeve.Keys,
            "a workload channel declared on one side and not the other is a hint nobody receives");

        foreach (var (name, wire) in library)
            wire.Should().Be(reeve[Prefix + name],
                $"'{name}' must ride the same Redis key on both sides of the seam");
    }

    [Fact]
    public void The_declared_channel_list_covers_every_workload_channel()
        => WorkloadClusterChannels.All.Should().BeEquivalentTo(
            Constants(typeof(WorkloadClusterChannels), _ => true).Values,
            "the list is what a host reads to know which keys to provision");
}
