using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotFieldNamingTests
{
    private sealed class MapConfig
    {
        public Dictionary<string, MapEntry>? Entries { get; init; }

        public List<MapEntry>? Items { get; init; }
    }

    private sealed class MapEntry
    {
        public string? Password { get; init; }
    }

    private sealed class MapDescriptor : IAppliedSnapshotDescriptor<MapConfig>
    {
        public string Feature => "map";

        public string Section => "Map";

        public int SchemaVersion => 1;

        public IReadOnlyList<string> SecretFields { get; } = ["Entries:*:Password", "Items:*:Password"];

        public string DataProtectionPurpose => "Reeve.Tests.Map.v1";

        public IReadOnlyList<string> Validate(MapConfig declared) => [];
    }

    private static AppliedSnapshotDeclared Declare(params (string Key, string Value)[] pairs)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(pairs.Select(pair => new KeyValuePair<string, string?>($"Map:{pair.Key}", pair.Value))).Build();
        return new AppliedSnapshotCodec<MapConfig>(new MapDescriptor(), c => c.Get<MapConfig>()).Declare(configuration.GetSection("Map"), "Map");
    }

    [Fact]
    public void A_map_with_numeric_keys_is_named_by_its_keys_like_the_installed_snapshot_names_it()
    {
        var declared = Declare(("Entries:7:Password_REF", "vault:kv/a#p"), ("Entries:9:Password_REF", "vault:kv/b#p"));

        declared.Forms.Select(form => form.Display).Should().Equal("Entries:7:Password", "Entries:9:Password");
    }

    [Fact]
    public void A_sparse_array_is_named_by_position_like_the_installed_snapshot_names_it()
    {
        var declared = Declare(("Items:0:Password_REF", "vault:kv/a#p"), ("Items:2:Password_REF", "vault:kv/b#p"));

        declared.Forms.Select(form => form.Display).Should().Equal("Items:0:Password", "Items:1:Password");
    }
}
