using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Tests.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class ManagedIndexesLiveTests : IDisposable
{
    private const string Token = "test-pat-live-token-0123456789";

    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static string Item(string key, string extra = "") =>
        "{ \"Key\": \"" + key + "\", \"Name\": \"" + key + "\", \"Url\": \"https://github.com/" + key + "/index.json\"" + extra + " }";

    private static string Document(params string[] items) =>
        "{ \"Managed\": { \"Indexes\": { \"Indexes\": [" + string.Join(",", items) + "] } } }";

    private async Task BootAsync(string document)
    {
        harness.Write("indexes.json", document);
        harness.BootIndexes();
        await harness.ValidateAsync();
    }

    private IReadOnlyList<string?> Keys() => harness.Indexes.TryGet()!.Indexes.Select(index => index.Key).ToList();

    [Fact]
    public async Task The_declared_indexes_are_the_record_and_the_feature_is_managed()
    {
        await BootAsync(Document(Item("acme"), Item("globex")));

        harness.Indexes.IsManaged.Should().BeTrue();
        Keys().Should().BeEquivalentTo("acme", "globex");
        harness.Indexes.Invoking(feature => feature.EnsureWritable()).Should().Throw<FeatureManagedException>();
    }

    [Fact]
    public async Task An_index_added_to_the_file_and_one_removed_take_effect_without_a_restart()
    {
        await BootAsync(Document(Item("acme")));

        harness.Write("indexes.json", Document(Item("acme"), Item("globex")));
        harness.RepositorySyncs.ClearReceivedCalls();
        harness.Poll();
        Keys().Should().BeEquivalentTo("acme", "globex");
        await harness.RepositorySyncs.Received(1).StartDueAsync();

        harness.Write("indexes.json", Document(Item("globex")));
        harness.Poll();
        Keys().Should().BeEquivalentTo("globex");
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_plain_token_is_registered_for_redaction_at_boot_and_a_token_first_seen_on_a_reload_is_too()
    {
        await BootAsync(Document(Item("acme", ", \"Token\": \"" + Token + "\"")));
        harness.Secrets.Mask("log " + Token).Should().NotContain(Token);

        const string rotated = "test-pat-rotated-token-9876543210";
        harness.Write("indexes.json", Document(Item("acme", ", \"Token\": \"" + rotated + "\"")));
        harness.Poll();

        harness.Secrets.Mask("log " + rotated).Should().NotContain(rotated);
        harness.Indexes.TryGet()!.Indexes.Single().Token!.Value.Should().Be(rotated);
    }

    [Fact]
    public async Task An_invalid_change_keeps_the_last_valid_indexes_and_reports_without_the_token()
    {
        await BootAsync(Document(Item("acme", ", \"Token\": \"" + Token + "\"")));

        harness.Write("indexes.json", Document(Item("acme", ", \"Token\": \"" + Token + "\", \"Colour\": \"red\""), Item("Bad Key")));
        harness.Poll();

        Keys().Should().BeEquivalentTo("acme");
        harness.Error.Should().NotBeNull();
        harness.Error!.Reason.Should().NotContain(Token);
    }

    [Fact]
    public async Task A_token_file_added_on_a_reload_without_a_boot_binding_is_refused_until_a_restart()
    {
        await BootAsync(Document(Item("acme")));

        harness.Write("indexes.json", Document(Item("acme", ", \"Token_FILE\": \"/run/secrets/index-token\"")));
        harness.Poll();

        harness.Indexes.TryGet()!.Indexes.Single().Token.Should().BeNull();
        harness.Error.Should().NotBeNull();
        harness.Error!.Reason.Should().Contain("restart to apply");

        harness.Write("indexes.json", Document(Item("acme")));
        harness.Poll();
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_reorder_keeps_each_boot_resolved_token_with_its_index()
    {
        harness.Bindings.Add(FeatureKeys.Indexes, "a", "Token", ManagedSecretForm.File, "/run/secrets/a", "token-of-a");
        harness.Bindings.Add(FeatureKeys.Indexes, "b", "Token", ManagedSecretForm.File, "/run/secrets/b", "token-of-b");
        const string withA = ", \"Token_FILE\": \"/run/secrets/a\"";
        const string withB = ", \"Token_FILE\": \"/run/secrets/b\"";
        await BootAsync(Document(Item("a", withA), Item("b", withB)));

        harness.Write("indexes.json", Document(Item("b", withB), Item("a", withA)));
        harness.Poll();

        harness.Error.Should().BeNull();
        var tokens = harness.Indexes.TryGet()!.Indexes.ToDictionary(index => index.Key!, index => index.Token!.Value);
        tokens.Should().Contain("a", "token-of-a").And.Contain("b", "token-of-b");
        harness.Indexes.TryGet()!.Indexes.Select(index => index.Key).Should().Equal("b", "a");
    }

    [Fact]
    public async Task Inserting_and_removing_entries_around_a_boot_resolved_token_need_no_restart()
    {
        harness.Bindings.Add(FeatureKeys.Indexes, "b", "Token", ManagedSecretForm.File, "/run/secrets/b", "token-of-b");
        const string withB = ", \"Token_FILE\": \"/run/secrets/b\"";
        await BootAsync(Document(Item("a"), Item("b", withB)));

        harness.Write("indexes.json", Document(Item("c"), Item("a"), Item("b", withB)));
        harness.Poll();
        harness.Error.Should().BeNull();
        harness.Indexes.TryGet()!.Indexes.Single(index => index.Key == "b").Token!.Value.Should().Be("token-of-b");

        harness.Write("indexes.json", Document(Item("b", withB)));
        harness.Poll();
        harness.Error.Should().BeNull();
        harness.Indexes.TryGet()!.Indexes.Should().ContainSingle().Which.Token!.Value.Should().Be("token-of-b");
    }

    [Fact]
    public async Task Removing_the_whole_section_is_an_alert_that_keeps_the_last_list_and_never_applies_an_empty_one()
    {
        harness.Bindings.Add(FeatureKeys.Indexes, "a", "Token", ManagedSecretForm.File, "/run/secrets/a", "token-of-a");
        await BootAsync(Document(Item("a", ", \"Token_FILE\": \"/run/secrets/a\"")));

        harness.Write("indexes.json", "{ }");
        harness.Poll();

        harness.Error.Should().NotBeNull();
        harness.Error!.Reason.Should().Contain("no longer present").And.NotContain("token-of-a");
        harness.Indexes.TryGet()!.Indexes.Should().ContainSingle().Which.Token!.Value.Should().Be("token-of-a");
    }

    [Fact]
    public async Task A_host_started_without_the_section_does_not_manage_the_indexes_whatever_secrets_it_resolved_before()
    {
        harness.Bindings.Add(FeatureKeys.Indexes, "a", "Token", ManagedSecretForm.File, "/run/secrets/a", "token-of-a");
        harness.Write("indexes.json", "{ }");
        harness.BootIndexes();
        await harness.ValidateAsync();

        harness.Indexes.IsManaged.Should().BeFalse();
    }

    [Fact]
    public async Task A_boot_resolved_token_is_registered_for_redaction()
    {
        harness.Bindings.Add(FeatureKeys.Indexes, "a", "Token", ManagedSecretForm.Reference, "home:idx#a", "test-pat-resolved-from-reference");

        await BootAsync(Document(Item("a", ", \"Token_REF\": \"home:idx#a\"")));

        harness.Secrets.Mask("log test-pat-resolved-from-reference").Should().NotContain("test-pat-resolved-from-reference");
    }

    [Fact]
    public async Task A_misspelt_key_stops_the_boot_and_names_the_key()
    {
        harness.Write("indexes.json", Document(Item("acme", ", \"Prority\": 3")));
        harness.BootIndexes();

        var boot = () => harness.ValidateAsync();

        (await boot.Should().ThrowAsync<ManagedConfigurationException>()).Which.Message.Should().Contain("Prority");
    }

    [Fact]
    public async Task A_declared_priority_enabled_flag_and_branch_are_the_record_and_each_index_keeps_its_own()
    {
        await BootAsync(Document(
            Item("a", ", \"Priority\": 5, \"Enabled\": false, \"Branch\": \" dev \""),
            Item("b")));

        var declared = harness.Indexes.TryGet()!.Indexes.ToDictionary(index => index.Key!);
        (declared["a"].Priority, declared["a"].Enabled, declared["a"].Branch).Should().Be((5, false, "dev"));
        (declared["b"].Priority, declared["b"].Enabled, declared["b"].Branch).Should().Be((0, true, "main"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"junk\"")]
    public async Task A_non_object_array_element_is_refused_at_its_own_position_and_no_index_receives_anothers_token(string element)
    {
        var tokened = Item("a", ", \"Token\": \"test-pat-token-of-a-0123456789\"");
        harness.Write("indexes.json", "{ \"Managed\": { \"Indexes\": { \"Indexes\": [ " + element + ", " + tokened + ", " + Item("b") + " ] } } }");
        harness.BootIndexes();

        var boot = () => harness.ValidateAsync();

        var refused = (await boot.Should().ThrowAsync<ManagedConfigurationException>()).Which;
        refused.Message.Should().Contain("Indexes:0:Key").And.NotContain("Indexes:1:").And.NotContain("Indexes:2:");
        harness.Indexes.TryGet().Should().BeNull();
    }

    [Fact]
    public async Task A_boot_resolved_token_stays_with_its_index_when_a_non_object_element_precedes_it_on_a_reload()
    {
        harness.Bindings.Add(FeatureKeys.Indexes, "a", "Token", ManagedSecretForm.File, "/run/secrets/a", "token-of-a");
        const string withA = ", \"Token_FILE\": \"/run/secrets/a\"";
        await BootAsync(Document(Item("a", withA), Item("b")));

        harness.Write("indexes.json", "{ \"Managed\": { \"Indexes\": { \"Indexes\": [ \"junk\", " + Item("a", withA) + ", " + Item("b") + " ] } } }");
        harness.Poll();

        harness.Error.Should().NotBeNull();
        var kept = harness.Indexes.TryGet()!.Indexes.ToDictionary(index => index.Key!);
        kept["a"].Token!.Value.Should().Be("token-of-a");
        kept["b"].Token.Should().BeNull();
    }
}
