using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedEgressLiveTests : IDisposable
{
    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static string Section(params string[] privateHosts) =>
        Document(privateHosts.Select(host => Entry("PrivateHost", host)));

    private static string Entry(string kind, string pattern) => "{ \"Kind\": \"" + kind + "\", \"Pattern\": \"" + pattern + "\" }";

    private static string Document(IEnumerable<string> entries) =>
        "{ \"Managed\": { \"Egress\": { \"Entries\": [" + string.Join(",", entries) + "] } } }";

    private bool Admits(string host) => harness.Egress.Current.AllowedPrivateHostPatterns.Any(pattern => pattern.MatchesHost(host));

    [Fact]
    public async Task An_entry_added_to_a_file_admits_and_one_removed_stops_admitting_without_a_restart()
    {
        harness.Write("egress.json", Section("nas.lan"));
        harness.BootEgress();
        await harness.ValidateAsync();
        Admits("nas.lan").Should().BeTrue();
        Admits("cam.lan").Should().BeFalse();

        harness.Write("egress.json", Section("nas.lan", "cam.lan"));
        harness.Poll();
        Admits("cam.lan").Should().BeTrue();

        harness.Write("egress.json", Section("cam.lan"));
        harness.Poll();
        Admits("nas.lan").Should().BeFalse();
        Admits("cam.lan").Should().BeTrue();
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task A_disappearing_egress_section_keeps_the_allowlist_and_reports_instead_of_emptying_it()
    {
        harness.Write("egress.json", Section("nas.lan"));
        harness.BootEgress();
        await harness.ValidateAsync();

        harness.Write("egress.json", """{ "Other": { "Key": 1 } }""");
        harness.Poll();

        Admits("nas.lan").Should().BeTrue();
        harness.Error.Should().NotBeNull();
        harness.Error!.Feature.Should().Be(FeatureKeys.Egress);
    }

    [Fact]
    public async Task Many_bad_entries_report_a_reason_short_enough_to_raise_as_an_alert()
    {
        harness.Write("egress.json", Section("nas.lan"));
        harness.BootEgress();
        await harness.ValidateAsync();

        harness.Write("egress.json", Document(Enumerable.Range(0, 60).Select(_ => Entry("Bogus", "x"))));
        harness.Poll();

        harness.Error!.Reason.Length.Should().BeLessThanOrEqualTo(300);
        harness.Error.Reason.Should().Contain("more");
        Admits("nas.lan").Should().BeTrue();
    }

    [Fact]
    public async Task A_misspelled_entries_key_is_refused_instead_of_emptying_the_allowlist()
    {
        harness.Write("egress.json", """{ "Managed": { "Egress": { "Entires": [ { "Kind": "PrivateHost", "Pattern": "nas.lan" } ] } } }""");
        harness.BootEgress();

        var boot = () => harness.ValidateAsync();

        var thrown = await boot.Should().ThrowAsync<ManagedConfigurationException>();
        thrown.Which.Reasons.Should().ContainSingle().Which.Should().Contain("Entires");
    }

    [Theory]
    [InlineData("bad pattern with spaces/and/path")]
    [InlineData("https://registry.example.com")]
    public async Task An_invalid_host_pattern_is_reported_and_the_last_valid_list_stays(string pattern)
    {
        harness.Write("egress.json", Document([Entry("Host", "api.example.com")]));
        harness.BootEgress();
        await harness.ValidateAsync();

        harness.Write("egress.json", Document([Entry("Host", pattern)]));
        harness.Poll();

        harness.Error.Should().NotBeNull();
        harness.Error!.Feature.Should().Be(FeatureKeys.Egress);
        harness.Egress.Current.AllowedHostPatterns.Should().ContainSingle()
            .Which.MatchesHost("api.example.com").Should().BeTrue();
    }

    [Fact]
    public async Task An_invalid_host_pattern_refuses_the_start()
    {
        harness.Write("egress.json", Document([Entry("Host", "https://registry.example.com")]));
        harness.BootEgress();

        var boot = () => harness.ValidateAsync();

        await boot.Should().ThrowAsync<ManagedConfigurationException>();
    }
}
