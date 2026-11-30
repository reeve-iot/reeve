using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedSecretBindingsTests
{
    private const string Feature = "indexes";
    private const string Secret = "glpat-boot-resolved-value";

    private static IConfigurationSection Entry(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(pair => new KeyValuePair<string, string?>($"Managed:Indexes:Indexes:0:{pair.Key}", pair.Value)))
            .Build().GetSection("Managed:Indexes:Indexes:0");

    private static ManagedSecretBindings Bound(ManagedSecretForm form = ManagedSecretForm.File, string source = "/run/secrets/a")
    {
        var bindings = new ManagedSecretBindings();
        bindings.Add(Feature, "a", "Token", form, source, Secret);
        return bindings;
    }

    [Fact]
    public void A_declared_file_with_the_boot_path_gets_the_boot_value_for_its_identity_wherever_the_entry_sits()
    {
        var result = Bound().Resolve(Feature, "a", "Token", Entry(("Key", "a"), ("Token_FILE", "/run/secrets/a")));

        result.Value.Should().Be(Secret);
        result.Refusal.Should().BeNull();
    }

    [Fact]
    public void The_identity_and_the_key_casing_of_the_file_do_not_matter()
    {
        var result = Bound().Resolve(Feature, " A ", "Token", Entry(("token_file", "/run/secrets/a")));

        result.Value.Should().Be(Secret);
    }

    [Fact]
    public void An_entry_the_boot_did_not_see_a_changed_path_and_a_form_switch_are_refused_without_the_value()
    {
        var bindings = Bound();

        var renamed = bindings.Resolve(Feature, "b", "Token", Entry(("Token_FILE", "/run/secrets/a")));
        var moved = bindings.Resolve(Feature, "a", "Token", Entry(("Token_FILE", "/run/secrets/other")));
        var switched = bindings.Resolve(Feature, "a", "Token", Entry(("Token_REF", "home:idx#a")));

        foreach (var result in new[] { renamed, moved, switched })
        {
            result.Value.Should().BeNull();
            result.Refusal.Should().Contain("restart to apply").And.NotContain(Secret).And.NotContain("/run/secrets");
        }

        renamed.Refusal.Should().StartWith("Indexes:Indexes:b:Token");
    }

    [Fact]
    public void A_plain_value_is_read_from_the_live_entry_and_a_plain_value_beside_a_file_is_refused()
    {
        var bindings = Bound();

        bindings.Resolve(Feature, "a", "Token", Entry(("Token", "live-value"))).Value.Should().Be("live-value");
        bindings.Resolve(Feature, "a", "Token", Entry(("Key", "a"))).Should().Be(default(ManagedSecret));
        var both = bindings.Resolve(Feature, "a", "Token", Entry(("Token", "live-value"), ("Token_FILE", "/run/secrets/a")));
        both.Value.Should().BeNull();
        both.Refusal.Should().Contain("more than one source").And.NotContain("live-value");
    }

    [Fact]
    public void A_binding_of_another_feature_or_field_is_not_found()
    {
        var bindings = Bound();
        var entry = Entry(("Token_FILE", "/run/secrets/a"));

        bindings.Resolve("object-storage", "a", "Token", entry).Refusal.Should().NotBeNull();
        bindings.Resolve(Feature, "a", "SecretKey", Entry(("SecretKey_FILE", "/run/secrets/a"))).Refusal.Should().NotBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_binding_without_an_identity_is_not_kept(string? identity)
    {
        var bindings = new ManagedSecretBindings();

        bindings.Add(Feature, identity, "Token", ManagedSecretForm.File, "/run/secrets/a", Secret);

        bindings.Values.Should().BeEmpty();
    }

    [Fact]
    public void A_declared_reference_with_the_boot_reference_gets_the_boot_value()
    {
        var result = Bound(ManagedSecretForm.Reference, "home:idx#a").Resolve(Feature, "a", "Token", Entry(("Token_REF", "home:idx#a")));

        result.Value.Should().Be(Secret);
        result.Refusal.Should().BeNull();
    }

    [Fact]
    public void A_reference_that_changed_or_became_a_file_is_refused()
    {
        var bindings = Bound(ManagedSecretForm.Reference, "home:idx#a");

        bindings.Resolve(Feature, "a", "Token", Entry(("Token_REF", "home:idx#other"))).Value.Should().BeNull();
        bindings.Resolve(Feature, "a", "Token", Entry(("Token_FILE", "home:idx#a"))).Value.Should().BeNull();
    }

    [Theory]
    [InlineData("Managed:Indexes:0", "Indexes:b:Token")]
    [InlineData("managed:Indexes:0", "Indexes:b:Token")]
    [InlineData("Managedx:Indexes:0", "Managedx:Indexes:b:Token")]
    [InlineData("Other:Indexes:0", "Other:Indexes:b:Token")]
    public void A_refusal_names_the_entry_relative_to_the_managed_section_only(string entryPath, string expected)
    {
        var entry = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(entryPath + ":Token_FILE", "/run/secrets/a")])
            .Build().GetSection(entryPath);

        new ManagedSecretBindings().Resolve(Feature, "b", "Token", entry).Refusal.Should().StartWith(expected);
    }

    [Fact]
    public void An_empty_file_declaration_beside_a_reference_is_a_reference()
    {
        var result = Bound(ManagedSecretForm.Reference, "home:idx#a")
            .Resolve(Feature, "a", "Token", Entry(("Token_FILE", string.Empty), ("Token_REF", "home:idx#a")));

        result.Value.Should().Be(Secret);
        result.Refusal.Should().BeNull();
    }
}
