using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotShaPinTests
{
    private const string SectionPath = "Managed:SnapshotTest";

    private sealed class MapEntry
    {
        public string? Url { get; init; }

        public string? Password { get; init; }
    }

    private sealed class MapConfig
    {
        public Dictionary<string, MapEntry>? Providers { get; init; }

        public string[]? Mirrors { get; init; }
    }

    private static IConfigurationSection Section(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(pair => new KeyValuePair<string, string?>($"{SectionPath}:{pair.Key}", pair.Value)))
            .Build()
            .GetSection(SectionPath);

    [Fact]
    public void A_declaration_with_every_secret_form_in_a_list_keeps_the_sha_and_document_it_had_before_the_codec_was_reworked()
    {
        var declared = new AppliedSnapshotCodec<AppliedSnapshotTestConfig>(new AppliedSnapshotTestFeature(), c => c.Get<AppliedSnapshotTestConfig>()).Declare(
            Section(
                ("Name", "pinned"),
                ("Limit", "3"),
                ("Token_REF", "vault:kv/app#token"),
                ("Endpoints:0:Url", "https://a.example"),
                ("Endpoints:0:Password_FILE", "/run/secrets/a"),
                ("Endpoints:1:Url", "https://b.example"),
                ("Endpoints:1:Password_REF", "vault:kv/app#b"),
                ("Endpoints:2:Url", "https://c.example"),
                ("Endpoints:2:Password", "inline-secret-value")),
            SectionPath);

        declared.Problems.Should().BeEmpty();
        declared.CanonicalText.Should().Be(
            """{"config":{"Endpoints":[{"Password_FILE":"/run/secrets/a","Url":"https://a.example"},{"Password_REF":"vault:kv/app#b","Url":"https://b.example"},{"Password":"inline-secret-value","Url":"https://c.example"}],"Limit":3,"Name":"pinned","Token_REF":"vault:kv/app#token"},"schema":1}""");
        declared.Sha.Should().Be("f85bc8ba7255dfdda68ac47103fae921b643613adc23446aa54a916f2cb99cac");
    }

    [Fact]
    public void A_declaration_with_secrets_in_a_map_keeps_the_sha_and_document_it_had_before_the_codec_was_reworked()
    {
        var declared = new AppliedSnapshotCodec<MapConfig>(new MapDescriptor(), c => c.Get<MapConfig>()).Declare(
            Section(
                ("Providers:docker:Url", "unix:///var/run/docker.sock"),
                ("Providers:docker:Password_REF", "vault:kv/docker#token"),
                ("Providers:kubernetes:Url", "https://k8s.example"),
                ("Providers:kubernetes:Password_FILE", "/run/secrets/kube"),
                ("Mirrors:0", "https://m1.example"),
                ("Mirrors:1", "https://m2.example")),
            SectionPath);

        declared.Problems.Should().BeEmpty();
        declared.CanonicalText.Should().Be(
            """{"config":{"Mirrors":["https://m1.example","https://m2.example"],"Providers":{"docker":{"Password_REF":"vault:kv/docker#token","Url":"unix:///var/run/docker.sock"},"kubernetes":{"Password_FILE":"/run/secrets/kube","Url":"https://k8s.example"}}},"schema":2}""");
        declared.Sha.Should().Be("e64084f8886ddbaffb7cdc994fec7c3d37420da3acc37db6a20037a883587f17");
    }

    private sealed class MapDescriptor : IAppliedSnapshotDescriptor<MapConfig>
    {
        public string Feature => "pin-map";

        public string Section => "SnapshotTest";

        public int SchemaVersion => 2;

        public IReadOnlyList<string> SecretFields { get; } = ["Providers:*:Password"];

        public string DataProtectionPurpose => "Reeve.Tests.PinMap.v1";

        public IReadOnlyList<string> Validate(MapConfig declared) => [];
    }
}
