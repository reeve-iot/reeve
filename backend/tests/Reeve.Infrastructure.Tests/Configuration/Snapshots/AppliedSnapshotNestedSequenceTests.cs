using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotNestedSequenceTests
{
    private sealed class Credential
    {
        public string? Password { get; init; }
    }

    private sealed class Group
    {
        public List<Credential>? Credentials { get; init; }
    }

    private sealed class MutableMapConfig
    {
        public Dictionary<string, Group>? Groups { get; init; }
    }

    private sealed class ReadOnlyMapConfig
    {
        public IReadOnlyDictionary<string, Group>? Groups { get; init; }
    }

    private sealed class ListConfig
    {
        public List<Group>? Groups { get; init; }
    }

    private sealed class ArrayConfig
    {
        public Group[]? Groups { get; init; }
    }

    private static readonly string[] SecretFields = ["Groups:*:Credentials:*:Password"];

    private static IReadOnlyList<string> DisplaysOf<TConfig>(params (string Key, string Value)[] pairs)
        where TConfig : class
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(pair => new KeyValuePair<string, string?>($"Nested:{pair.Key}", pair.Value)))
            .Build();
        var declared = new AppliedSnapshotCodec<TConfig>(new AppliedSnapshotShapeDescriptor<TConfig>(SecretFields), c => c.Get<TConfig>()).Declare(configuration.GetSection("Nested"), "Nested");
        declared.Problems.Should().BeEmpty();
        return declared.Forms.Select(form => form.Display).ToArray();
    }

    [Fact]
    public void A_list_inside_a_mutable_map_is_named_by_position_and_the_map_by_key()
    {
        var displays = DisplaysOf<MutableMapConfig>(
            ("Groups:a:Credentials:0:Password_REF", "vault:kv/a#p"), ("Groups:a:Credentials:2:Password_REF", "vault:kv/b#p"));

        displays.Should().Equal("Groups:a:Credentials:0:Password", "Groups:a:Credentials:1:Password");
    }

    [Fact]
    public void A_list_inside_a_read_only_map_is_named_by_position_and_the_map_by_key()
    {
        var displays = DisplaysOf<ReadOnlyMapConfig>(
            ("Groups:a:Credentials:0:Password_REF", "vault:kv/a#p"), ("Groups:a:Credentials:2:Password_REF", "vault:kv/b#p"));

        displays.Should().Equal("Groups:a:Credentials:0:Password", "Groups:a:Credentials:1:Password");
    }

    [Fact]
    public void A_list_inside_a_list_is_named_by_bound_position_at_both_levels()
    {
        var displays = DisplaysOf<ListConfig>(
            ("Groups:0:Credentials:0:Password_REF", "vault:kv/a#p"), ("Groups:2:Credentials:2:Password_REF", "vault:kv/b#p"));

        displays.Should().Equal("Groups:0:Credentials:0:Password", "Groups:1:Credentials:0:Password");
    }

    [Fact]
    public void A_list_inside_an_array_is_named_by_bound_position_at_both_levels()
    {
        var displays = DisplaysOf<ArrayConfig>(
            ("Groups:0:Credentials:0:Password_REF", "vault:kv/a#p"), ("Groups:2:Credentials:2:Password_REF", "vault:kv/b#p"));

        displays.Should().Equal("Groups:0:Credentials:0:Password", "Groups:1:Credentials:0:Password");
    }
}
