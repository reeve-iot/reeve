using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotCarriedFormTests
{
    private const string SectionPath = "Managed:Carried";

    private enum ProviderKind
    {
        Docker,
        Kubernetes
    }

    private sealed class Entry
    {
        public string? Url { get; init; }

        public string? Password { get; init; }
    }

    private sealed class ListConfig
    {
        public List<Entry>? Entries { get; init; }
    }

    private sealed class DefaultedListConfig
    {
        public List<Entry> Entries { get; init; } = [new Entry { Url = "https://default.example" }];
    }

    private sealed class EnumMapConfig
    {
        public Dictionary<ProviderKind, Entry>? Providers { get; init; }
    }

    private sealed class IntMapConfig
    {
        public Dictionary<int, Entry>? Slots { get; init; }
    }

    private sealed class Unplaceable
    {
        public string? Password { get; init; }
    }

    private sealed class UnplaceableConfig
    {
        public string? Name { get; init; }

        public Unplaceable? Inner { get; }
    }

    private sealed class NumericSecretConfig
    {
        public int? Limit { get; init; }
    }

    private sealed class Descriptor<TConfig>(params string[] secretFields) : IAppliedSnapshotDescriptor<TConfig>
        where TConfig : class
    {
        public string Feature => "carried";

        public string Section => "Carried";

        public int SchemaVersion => 1;

        public IReadOnlyList<string> SecretFields { get; } = secretFields;

        public string DataProtectionPurpose => "Reeve.Tests.Carried.v1";

        public IReadOnlyList<string> Validate(TConfig declared) => [];
    }

    private static AppliedSnapshotDeclared Declare<TConfig>(string[] secretFields, params (string Key, string? Value)[] pairs)
        where TConfig : class
    {
        var section = new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(pair => new KeyValuePair<string, string?>($"{SectionPath}:{pair.Key}", pair.Value)))
            .Build()
            .GetSection(SectionPath);
        return new AppliedSnapshotCodec<TConfig>(new Descriptor<TConfig>(secretFields), c => c.Get<TConfig>()).Declare(section, SectionPath);
    }

    private static JsonObject ElementWith(JsonNode? elements, string url) =>
        elements!.AsArray().Select(node => node!.AsObject()).Single(element => (string?)element["Url"] == url);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("scalar")]
    public void A_secret_stays_on_its_own_element_when_the_binder_skips_the_element_before_it(string? skipped)
    {
        var declared = Declare<ListConfig>(
            ["Entries:*:Password"],
            ("Entries:0:Url", "https://a.example"),
            ("Entries:1", skipped),
            ("Entries:2:Url", "https://c.example"),
            ("Entries:2:Password_FILE", "/run/secrets/c"));

        declared.Problems.Should().BeEmpty();
        var entries = declared.Tree!["Entries"]!.AsArray();
        ElementWith(entries, "https://c.example")["Password_FILE"]!.GetValue<string>().Should().Be("/run/secrets/c");
        ElementWith(entries, "https://a.example").ContainsKey("Password_FILE").Should().BeFalse();
        declared.Forms.Should().ContainSingle();
    }

    [Fact]
    public void Two_secrets_of_different_kinds_stay_on_their_elements_when_the_binder_skips_one_between_them()
    {
        var declared = Declare<ListConfig>(
            ["Entries:*:Password"],
            ("Entries:0:Url", "https://a.example"),
            ("Entries:0:Password_REF", "vault:kv/a#p"),
            ("Entries:1", ""),
            ("Entries:2:Url", "https://c.example"),
            ("Entries:2:Password", "inline-secret-value"));

        declared.Problems.Should().BeEmpty();
        var entries = declared.Tree!["Entries"]!.AsArray();
        ElementWith(entries, "https://a.example")["Password_REF"]!.GetValue<string>().Should().Be("vault:kv/a#p");
        ElementWith(entries, "https://c.example")["Password"]!.GetValue<string>().Should().Be("inline-secret-value");
    }

    [Fact]
    public void A_secret_in_a_map_keyed_by_an_enum_is_declared_under_the_key_the_stored_snapshot_uses()
    {
        var declared = Declare<EnumMapConfig>(
            ["Providers:*:Password"],
            ("Providers:docker:Url", "https://docker.example"),
            ("Providers:docker:Password_REF", "vault:kv/docker#p"));

        declared.Problems.Should().BeEmpty();
        declared.Tree!["Providers"]!["Docker"]!["Password_REF"]!.GetValue<string>().Should().Be("vault:kv/docker#p");
        declared.Forms.Should().ContainSingle().Which.Display.Should().Be("Providers:Docker:Password");
    }

    [Fact]
    public void A_secret_in_a_map_keyed_by_an_integer_is_declared_under_its_key()
    {
        var declared = Declare<IntMapConfig>(
            ["Slots:*:Password"],
            ("Slots:7:Url", "https://seven.example"),
            ("Slots:7:Password_FILE", "/run/secrets/seven"));

        declared.Problems.Should().BeEmpty();
        declared.Tree!["Slots"]!["7"]!["Password_FILE"]!.GetValue<string>().Should().Be("/run/secrets/seven");
    }

    [Fact]
    public void A_secret_stays_on_its_own_element_when_the_binder_appends_to_a_collection_that_has_a_default_element()
    {
        var declared = Declare<DefaultedListConfig>(
            ["Entries:*:Password"],
            ("Entries:0:Url", "https://a.example"),
            ("Entries:0:Password_FILE", "/run/secrets/a"));

        declared.Problems.Should().BeEmpty();
        var entries = declared.Tree!["Entries"]!.AsArray();
        ElementWith(entries, "https://a.example")["Password_FILE"]!.GetValue<string>().Should().Be("/run/secrets/a");
        ElementWith(entries, "https://default.example").ContainsKey("Password_FILE").Should().BeFalse();
    }

    [Fact]
    public void A_declared_secret_the_binder_has_no_place_for_refuses_the_declaration_and_names_its_field()
    {
        var declared = Declare<UnplaceableConfig>(
            ["Inner:Password"],
            ("Name", "a"),
            ("Inner:Password_FILE", "/run/secrets/inner"));

        declared.Problems.Should().Contain(problem => problem.Contains("Inner:Password"));
        declared.Sha.Should().BeNull();
    }

    [Fact]
    public void A_secret_reference_declared_for_a_setting_that_is_not_text_refuses_the_declaration_and_names_its_field()
    {
        var declared = Declare<NumericSecretConfig>(["Limit"], ("Limit_REF", "vault:kv/app#limit"));

        declared.Problems.Should().Contain(problem => problem.Contains("Limit"));
        declared.Sha.Should().BeNull();
    }

    [Fact]
    public void A_setting_that_is_not_text_is_still_refused_without_a_secret_form_when_its_value_is_malformed()
    {
        var declared = Declare<NumericSecretConfig>(["Limit"], ("Limit", "many"));

        declared.Problems.Should().NotBeEmpty();
        declared.Sha.Should().BeNull();
    }

    [Theory]
    [InlineData("Password")]
    [InlineData("Url")]
    public void A_value_that_imitates_a_form_carried_through_the_binder_is_refused_and_its_setting_is_named(string setting)
    {
        var declared = Declare<ListConfig>(["Entries:*:Password"], ($"Entries:0:{setting}", AppliedSnapshotJson.CarrierPrefix + "ref:0:vault:kv/other#p"));

        declared.Problems.Should().Contain(problem => problem.Contains($"Entries:0:{setting}"));
        declared.Sha.Should().BeNull();
    }
}
